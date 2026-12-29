namespace ProjectBeacon.Cli.Tests.NativeAgentHarness;

using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class AgentTurnSchedulerTests
{
    [Theory]
    [InlineData("beacon-local/qwen", true)]
    [InlineData("BEACON-LOCAL/Qwen", true)]
    [InlineData("gpt-5-mini", false)]
    [InlineData("claude-sonnet-4", false)]
    public void IsLocalModel_RecognizesOnlyTheBeaconLocalPrefix(string model, bool expected)
        => Assert.Equal(expected, AgentTurnScheduler.IsLocalModel(model));

    [Theory]
    [InlineData("beacon-local/qwen3-coder-30b", "qwen3-coder-30b")]
    [InlineData("beacon-local/", "")]
    public void LocalModelName_StripsThePrefix(string model, string expected)
        => Assert.Equal(expected, AgentTurnScheduler.LocalModelName(model));

    [Fact]
    public void ResolveWorkPriority_WithoutAuthorization_IsInteractive()
        => Assert.Equal(ModelWorkPriority.Interactive, AgentTurnScheduler.ResolveWorkPriority(null));

    [Fact]
    public void ResolveWorkPriority_WithAgentAuthorization_IsAgentTurn()
    {
        var controls = new AgentPromptControls(null, null, null) { HarnessAuthorization = Authorization(null) };
        Assert.Equal(ModelWorkPriority.AgentTurn, AgentTurnScheduler.ResolveWorkPriority(controls));
    }

    [Fact]
    public void ResolveWorkPriority_WithPipelineRole_IsPipeline()
    {
        var controls = new AgentPromptControls(null, null, null) { HarnessAuthorization = Authorization("reviewer") };
        Assert.Equal(ModelWorkPriority.Pipeline, AgentTurnScheduler.ResolveWorkPriority(controls));
    }

    [Fact]
    public async Task ResolveResidency_UntickedLocalModel_DefaultsToExclusive_RemoteIsAttached()
    {
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var gateway = new AgentTurnScheduler(modelRuntime, new StubModelSync(SchedulerMode.Complete));

        Assert.Equal(ModelResidencyPolicy.Exclusive, gateway.ResolveResidency("beacon-local/test-model"));
        Assert.Equal(ModelResidencyPolicy.Attached, gateway.ResolveResidency("gpt-5-mini"));
    }

    [Fact]
    public async Task ScheduleAsync_PassesResidencyAndPriorityToTheOneScheduler()
    {
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var sync = new StubModelSync(SchedulerMode.Complete);
        var gateway = new AgentTurnScheduler(modelRuntime, sync);
        var ran = false;

        await gateway.ScheduleAsync("beacon-local/test-model", null, _ =>
        {
            ran = true;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(ran);
        Assert.Equal((ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive), sync.Last);
    }

    [Fact]
    public async Task ScheduleAsync_SchedulerThrow_ReturnsFaultedTask()
    {
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        var gateway = new AgentTurnScheduler(modelRuntime, new StubModelSync(SchedulerMode.Throw));

        var task = gateway.ScheduleAsync("gpt-5-mini", null, _ => Task.CompletedTask, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothRuntimes_ScheduleTheSameSelectionIdentically(bool useMaf)
    {
        var temp = Path.Combine(Path.GetTempPath(), "beacon-turn-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var settings = new WorkstationSettings
        {
            AgentDataDir = Path.Combine(temp, ".beacon-agent", "data"),
            ModelRuntimePort = 8080
        };
        await using var modelRuntime = new ClientModelRuntime { SkipRealProcess = true };
        using var control = new HttpClient { BaseAddress = new Uri("https://beacon.test/") };
        var sync = new StubModelSync(SchedulerMode.Hang);
        IBeaconAgentRuntime runtime = useMaf
            ? new MafAgentRuntime(control, modelRuntime, sync, () => settings)
            : new NativeAgentRuntime(control, modelRuntime, sync, () => settings);

        try
        {
            var localSession = await runtime.CreateSessionAsync("local parity", CancellationToken.None);
            await runtime.SendPromptAsync(localSession, "hello", "beacon-local/test-model", CancellationToken.None);
            Assert.Equal((ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive), sync.Last);

            var remoteSession = await runtime.CreateSessionAsync("remote parity", CancellationToken.None);
            await runtime.SendPromptAsync(
                remoteSession,
                "hello",
                "gpt-5-mini",
                CancellationToken.None,
                new AgentPromptControls(null, null, null) { HarnessAuthorization = Authorization("planner") });
            Assert.Equal((ModelResidencyPolicy.Attached, ModelWorkPriority.Pipeline), sync.Last);
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static AgentHarnessAuthorization Authorization(string? pipelineRole) => new(
        "https://beacon.test/",
        "test-token",
        Guid.NewGuid(),
        null,
        Guid.NewGuid(),
        1,
        @"A:\work",
        DateTime.UtcNow.AddMinutes(5),
        PipelineRole: pipelineRole);

    private enum SchedulerMode
    {
        Complete,
        Hang,
        Throw
    }

    private sealed class StubModelSync(SchedulerMode mode) : IDaemonModelSync
    {
        public (ModelResidencyPolicy Residency, ModelWorkPriority Priority)? Last { get; private set; }

        public Task RunModelTaskAsync(ModelResidencyPolicy residency, ModelWorkPriority priority, Func<IModelTaskLease, Task> action, CancellationToken ct)
        {
            Last = (residency, priority);
            return mode switch
            {
                SchedulerMode.Complete => action(NoopModelTaskLease.Instance),
                SchedulerMode.Hang => Task.Delay(Timeout.InfiniteTimeSpan, ct),
                _ => throw new InvalidOperationException("scheduler rejected the task"),
            };
        }

        public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) => Task.CompletedTask;
        public Task RunLockedAsync(Func<Task> action, CancellationToken ct) => action();
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnloadAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncNowAsync(CancellationToken ct) => Task.CompletedTask;
        public void Release() { }
    }
}