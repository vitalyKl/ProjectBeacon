using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Application.Operations;
using ProjectBeacon.Infrastructure;

namespace ProjectBeacon.Infrastructure.Tests;

public sealed class PlatformHeartbeatHostedServiceTests
{
    [Fact]
    public async Task StopAsync_WaitsForInFlightHeartbeatBeforePublishingStopping()
    {
        var operations = new BlockingPlatformOperations();
        using var provider = new ServiceCollection()
            .AddSingleton<IPlatformOperationsService>(operations)
            .BuildServiceProvider();

        var service = new PlatformHeartbeatHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new PlatformHeartbeatOptions(PlatformServiceKind.Web, "Testing"),
            NullLogger<PlatformHeartbeatHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await operations.FirstHeartbeatStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal(1, operations.MaximumConcurrentWrites);
        Assert.Equal(
            new[] { PlatformServiceHealth.Healthy, PlatformServiceHealth.Stopping },
            operations.StartedWrites);
        Assert.Equal(new[] { PlatformServiceHealth.Stopping }, operations.CompletedWrites);
    }

    private sealed class BlockingPlatformOperations : IPlatformOperationsService
    {
        private readonly ConcurrentQueue<PlatformServiceHealth> _started = new();
        private readonly ConcurrentQueue<PlatformServiceHealth> _completed = new();
        private int _activeWrites;
        private int _maximumConcurrentWrites;

        public TaskCompletionSource<bool> FirstHeartbeatStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaximumConcurrentWrites => Volatile.Read(ref _maximumConcurrentWrites);
        public PlatformServiceHealth[] StartedWrites => _started.ToArray();
        public PlatformServiceHealth[] CompletedWrites => _completed.ToArray();

        public async Task RecordHeartbeatAsync(
            PlatformServiceHeartbeatWrite heartbeat,
            CancellationToken ct = default)
        {
            var active = Interlocked.Increment(ref _activeWrites);
            UpdateMaximum(active);
            _started.Enqueue(heartbeat.Health);

            try
            {
                if (heartbeat.Health == PlatformServiceHealth.Healthy)
                {
                    FirstHeartbeatStarted.TrySetResult(true);
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }

                _completed.Enqueue(heartbeat.Health);
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }

        public Task<PlatformOperationsSnapshot> GetSnapshotAsync(
            AdminActor actor,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        private void UpdateMaximum(int active)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maximumConcurrentWrites);
                if (active <= current)
                    return;
                if (Interlocked.CompareExchange(ref _maximumConcurrentWrites, active, current) == current)
                    return;
            }
        }
    }
}
