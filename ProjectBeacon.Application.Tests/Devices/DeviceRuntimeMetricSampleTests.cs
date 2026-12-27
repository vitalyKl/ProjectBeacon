namespace ProjectBeacon.Application.Tests;

using Application.Common;
using Application.Devices;
using Domain.Entities.Identity;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;

public sealed class DeviceRuntimeMetricSampleTests : IDisposable
{
    private const string MetricsProbe = """
        {"runtimeMetrics":{"model_switch_duration_ms":12.5,"runtime_start_duration_ms":300,"runtime_stop_duration_ms":40,"runtime_model_ready_duration_ms":250,"scheduler_queue_wait_ms":7.25,"runtime_active_requests":2,"runtime_resident_models":1,"runtime_vram_used_bytes":4294967296,"runtime_resource_admission_rejected_total":3,"runtime_start_failures_total":1,"runtime_recovery_total":2,"provider_request_failures_total":{"rate_limit":4,"server":1},"provider_first_token_latency_ms":88.5,"recent_switches":[{"model":"qwen","from":"llama","duration_ms":12.5,"outcome":"ready","at":"2026-12-28T12:00:00.0000000Z"}]}}
        """;

    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public DeviceRuntimeMetricSampleTests()
    {
        (_connection, _db, var unscoped) = HandlerSqlite.Open();
        unscoped.Dispose();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private BeaconDbFactory Factory() => HandlerSqlite.Factory(_connection);

    private async Task<User> SeedUserAsync(string login)
    {
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create(login, login + "@beacon.local", "hash");
            _db.Users.Add(user);
            await _db.SaveChangesAsync();
            return user;
        }
    }

    private async Task<Guid> SeedDeviceAsync(Guid userId, string tag)
    {
        var created = await new CreateDeviceHandler(Factory()).HandleAsync(
            new CreateDeviceCommand(new CreateDeviceRequest("laptop-" + tag, "fp-" + tag, userId)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);
        return created.Value!.Id;
    }

    private async Task BeatAsync(Guid deviceId, string probeJson)
    {
        var beat = await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(deviceId, probeJson, "{}")),
            TestContext.Current.CancellationToken);
        var success = beat.Success;
        Assert.True(success, beat.Error);
    }

    private async Task<IList<DeviceRuntimeMetricSampleDto>> ListAsync(Guid userId, Guid? deviceId = null)
        => (await new ListRuntimeMetricSamplesHandler(Factory()).HandleAsync(
            new ListRuntimeMetricSamplesCommand(new ListRuntimeMetricSamplesRequest(userId, deviceId)),
            TestContext.Current.CancellationToken)).Value!;

    [Fact]
    public async Task Heartbeat_WithRuntimeMetrics_RecordsParsedSample()
    {
        var user = await SeedUserAsync("metrics");
        var deviceId = await SeedDeviceAsync(user.Id, "metrics");

        await BeatAsync(deviceId, MetricsProbe);

        var sample = Assert.Single(await ListAsync(user.Id));
        Assert.Equal(deviceId, sample.DeviceId);
        Assert.Equal(12.5d, sample.ModelSwitchDurationMs);
        Assert.Equal(300d, sample.RuntimeStartDurationMs);
        Assert.Equal(40d, sample.RuntimeStopDurationMs);
        Assert.Equal(250d, sample.RuntimeModelReadyDurationMs);
        Assert.Equal(7.25d, sample.SchedulerQueueWaitMs);
        Assert.Equal(2L, sample.ActiveRequests);
        Assert.Equal(1L, sample.ResidentModels);
        Assert.Equal(4294967296L, sample.VramUsedBytes);
        Assert.Equal(3L, sample.AdmissionRejectedTotal);
        Assert.Equal(1L, sample.StartFailuresTotal);
        Assert.Equal(2L, sample.RecoveryTotal);
        Assert.Equal(88.5d, sample.ProviderFirstTokenLatencyMs);
        Assert.Equal(4L, sample.ProviderFailures["rate_limit"]);
        Assert.Equal(1L, sample.ProviderFailures["server"]);
        var switchEvent = Assert.Single(sample.RecentSwitches);
        Assert.Equal("qwen", switchEvent.Model);
        Assert.Equal("llama", switchEvent.From);
        Assert.Equal(12.5d, switchEvent.DurationMs);
        Assert.Equal("ready", switchEvent.Outcome);
        Assert.Equal(new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc), switchEvent.AtUtc);
    }

    [Fact]
    public async Task Heartbeat_WithoutRuntimeMetrics_RecordsNoSample()
    {
        var user = await SeedUserAsync("nometrics");
        var deviceId = await SeedDeviceAsync(user.Id, "nometrics");

        await BeatAsync(deviceId, """{"llamaSwapStatus":{"available":true}}""");

        Assert.Empty(await ListAsync(user.Id));
    }

    [Fact]
    public async Task Heartbeat_WithMalformedRuntimeMetrics_KeepsHeartbeatAndRecordsNoSample()
    {
        var user = await SeedUserAsync("malformed");
        var deviceId = await SeedDeviceAsync(user.Id, "malformed");

        await BeatAsync(deviceId, "not json");
        await BeatAsync(deviceId, """{"runtimeMetrics":5}""");

        Assert.Empty(await ListAsync(user.Id));
    }

    [Fact]
    public async Task ListRuntimeMetricSamples_IsScopedToTheUsersDevices()
    {
        var userA = await SeedUserAsync("user-a");
        var userB = await SeedUserAsync("user-b");
        var deviceA = await SeedDeviceAsync(userA.Id, "a");
        var deviceA2 = await SeedDeviceAsync(userA.Id, "a2");
        var deviceB = await SeedDeviceAsync(userB.Id, "b");

        await BeatAsync(deviceA, MetricsProbe);
        await BeatAsync(deviceB, MetricsProbe);

        Assert.Equal(deviceA, Assert.Single(await ListAsync(userA.Id)).DeviceId);
        Assert.Equal(deviceB, Assert.Single(await ListAsync(userB.Id)).DeviceId);
        Assert.Empty(await ListAsync(userA.Id, deviceA2));
    }

    [Fact]
    public async Task Heartbeat_PrunesRuntimeMetricSamples_KeepsTheLatestSixty()
    {
        var user = await SeedUserAsync("prune");
        var deviceId = await SeedDeviceAsync(user.Id, "prune");

        for (var i = 0; i < 61; i++)
            await BeatAsync(deviceId, MetricsProbe);

        Assert.Equal(60, (await ListAsync(user.Id)).Count);
    }

    [Fact]
    public async Task Heartbeat_WithPartialMetrics_LeavesMissingFieldsNull()
    {
        var user = await SeedUserAsync("partial");
        var deviceId = await SeedDeviceAsync(user.Id, "partial");

        await BeatAsync(deviceId, """{"runtimeMetrics":{"runtime_resident_models":2,"scheduler_queue_wait_ms":1.5}}""");

        var sample = Assert.Single(await ListAsync(user.Id));
        Assert.Equal(2L, sample.ResidentModels);
        Assert.Equal(1.5d, sample.SchedulerQueueWaitMs);
        Assert.Null(sample.ModelSwitchDurationMs);
        Assert.Null(sample.RuntimeStartDurationMs);
        Assert.Null(sample.ActiveRequests);
        Assert.Null(sample.ProviderFirstTokenLatencyMs);
        Assert.Empty(sample.ProviderFailures);
        Assert.Empty(sample.RecentSwitches);
    }
}