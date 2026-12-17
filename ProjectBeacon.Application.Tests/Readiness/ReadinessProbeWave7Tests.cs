namespace ProjectBeacon.Application.Tests.Readiness;

using Application.Common;
using Application.Authorization;
using Application.Devices;
using Application.Persistence;
using Application.Readiness;
using Application.Security;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Readiness;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Wave-7 gates for the outbound credential-owner probe (notifications/readiness contract
/// §10.6.1): a fully configured provider connection is probed on an enrolled, non-revoked,
/// currently reporting device of its owner; without such a device the run records the
/// workstation-not-reported unavailable state and queues nothing; incomplete configurations
/// keep the synchronous persisted-facts path; and the command completion maps the device's
/// sanitized outcome onto the readiness enums while persisting nothing else.
/// </summary>
public sealed class ReadinessProbeWave7Tests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly ISecretProtector _secrets = TestProtectors.Dev();
    private readonly Guid _ownerId;

    public ReadinessProbeWave7Tests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var user = User.Create("probe-owner", "probe-owner@beacon.local", "hash");
        _db.Users.Add(user);
        _db.SaveChanges();
        _ownerId = user.Id;
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Run_FullyConfigured_NoDevice_RecordsUnavailableAndQueuesNothing()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test", withKey: true);

        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);

        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.Unavailable, run.Value!.Status);
        Assert.Equal(ReadinessReason.WorkstationNotReported, run.Value.Reason);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Run_FullyConfigured_OfflineOrRevokedDevice_RecordsUnavailable()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test", withKey: true);

        var offline = DaemonDevice.Create("offline-device", _ownerId, "fp-off", "th-off", "tp-off");
        var revoked = DaemonDevice.Create("revoked-device", _ownerId, "fp-rev", "th-rev", "tp-rev");
        revoked.Heartbeat();
        revoked.Revoke();
        _db.DaemonDevices.AddRange(offline, revoked);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);

        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.Unavailable, run.Value!.Status);
        Assert.Equal(ReadinessReason.WorkstationNotReported, run.Value.Reason);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Run_IncompleteConfig_KeepsSynchronousResultAndQueuesNothing()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test", withKey: false);
        var device = SeedDevice(online: true);

        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);

        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.NotConfigured, run.Value!.Status);
        Assert.Equal(ReadinessReason.CredentialMissing, run.Value.Reason);
        Assert.Empty(await _db.WorkstationCommands.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true, "{\"outcome\":\"ok\",\"httpStatus\":200}", ReadinessStatus.Ready, ReadinessReason.None)]
    [InlineData(true, "{\"outcome\":\"authRejected\",\"httpStatus\":401}", ReadinessStatus.Failed, ReadinessReason.CredentialRejected)]
    [InlineData(true, "{\"outcome\":\"credentialMissing\"}", ReadinessStatus.Failed, ReadinessReason.CredentialMissing)]
    [InlineData(true, "{\"outcome\":\"rateLimited\",\"httpStatus\":429}", ReadinessStatus.Degraded, ReadinessReason.RateLimited)]
    [InlineData(true, "{\"outcome\":\"unreachable\"}", ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable)]
    [InlineData(true, "not-json", ReadinessStatus.Unavailable, ReadinessReason.ProviderUnreachable)]
    [InlineData(false, null, ReadinessStatus.Unavailable, ReadinessReason.WorkstationNotReported)]
    public async Task Completion_MapsSanitizedOutcomeOntoTheReadinessRow(
        bool success, string? resultJson, ReadinessStatus expectedStatus, ReadinessReason expectedReason)
    {
        var connection = SeedConnection("openai", "gpt-test", withKey: true);
        var device = SeedDevice(online: true);
        var command = WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.ProviderReadinessProbe,
            "{\"connectionId\":\"" + connection.Id + "\",\"providerId\":\"openai\",\"modelId\":\"gpt-test\",\"baseUrl\":\"https://example.invalid/v1\"}",
            requestedByUserId: _ownerId);
        _db.WorkstationCommands.Add(command);
        SeedCheckingRow(connection.Id);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await CommandCompletions.ApplyAsync(_db, command, success, resultJson, success ? null : "probe error", TestContext.Current.CancellationToken);

        var row = await _db.ReadinessChecks.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(connection.Id, row.TargetId);
        Assert.Equal(_ownerId, row.UserId);
        Assert.Equal(expectedStatus, row.Status);
        Assert.Equal(expectedReason, row.Reason);

        // Sanitization gate (§10.6/§10.6.1): the stored row carries only sanitized scalars.
        var serialized = System.Text.Json.JsonSerializer.Serialize(row);
        Assert.DoesNotContain("example.invalid", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-test", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completion_IgnoresOtherCommandKinds()
    {
        var connection = SeedConnection("openai", "gpt-test", withKey: true);
        var device = SeedDevice(online: true);
        var command = WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.GitSync,
            "{\"connectionId\":\"" + connection.Id + "\"}",
            requestedByUserId: _ownerId);
        _db.WorkstationCommands.Add(command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await CommandCompletions.ApplyAsync(_db, command, true, "{\"outcome\":\"ok\"}", null, TestContext.Current.CancellationToken);

        Assert.Empty(await _db.ReadinessChecks.ToListAsync(TestContext.Current.CancellationToken));
    }

    private AgentProviderConnection SeedConnection(string providerId, string modelId, bool withKey)
    {
        var connection = AgentProviderConnection.Create(
            _ownerId, providerId, modelId, "https://example.invalid/v1",
            withKey ? "v2:cipher-placeholder" : null);
        _db.AgentProviderConnections.Add(connection);
        _db.SaveChanges();
        return connection;
    }

    private DaemonDevice SeedDevice(bool online)
    {
        var device = DaemonDevice.Create("probe-device", _ownerId, "fp", "th", "tp");
        if (online)
            device.Heartbeat();
        _db.DaemonDevices.Add(device);
        _db.SaveChanges();
        return device;
    }

    private void SeedCheckingRow(Guid connectionId)
    {
        _db.ReadinessChecks.Add(ReadinessCheck.Create(
            _ownerId,
            ReadinessTargetKind.AgentProviderConnection,
            connectionId,
            ReadinessStatus.Checking,
            ReadinessReason.None,
            ReadinessEvaluator.CheckVersion,
            new string('a', 64),
            ReadinessConsent.CurrentVersion,
            DateTime.UtcNow));
    }

    private static ActorContext Actor(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
}