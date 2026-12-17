namespace ProjectBeacon.Application.Tests.Readiness;

using System.Text.Json;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Readiness;
using Application.Runtime;
using Application.Security;
using Domain.Entities.Agents;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Readiness;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Wave-2 gates for the opt-in readiness diagnostic (notifications/readiness contract
/// 2026-12-16 §6, §10.6, §9 step 5): consent recorded with the run, rate-limited runs,
/// sanitized persistence (no secrets or endpoints in stored metadata), staleness when the
/// configuration changes, account privacy of stored results, and the non-blocking MCP policy
/// states. The diagnostic never gates task work; these tests only exercise the diagnostic.
/// </summary>
public sealed class ReadinessWave2Tests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly ISecretProtector _secrets = TestProtectors.Dev();
    private readonly Guid _orgId;
    private readonly Guid _projectId;
    private readonly Guid _ownerId;
    private readonly Guid _memberId;
    private readonly Guid _outsiderId;

    public ReadinessWave2Tests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Readiness Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        _orgId = org.Id;

        var project = Project.Create("Readiness Project", "Original description", org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _projectId = project.Id;

        _ownerId = SeedUser("readiness-owner");
        _memberId = SeedUser("readiness-member");
        _outsiderId = SeedUser("readiness-outsider");

        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _ownerId, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _memberId, MemberRole.Member));
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Run_WithoutConsent_IsRefusedAndStoresNothing()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var handler = new RunReadinessCheckHandler(factory, _secrets);

        var run = await handler.HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id),
            TestContext.Current.CancellationToken);
        Assert.False(run.Success);
        Assert.Equal(ReadinessReason.ConsentRequired.ToString(), run.Error);

        var staleVersion = await handler.HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: "readiness-optin-v0"),
            TestContext.Current.CancellationToken);
        Assert.False(staleVersion.Success);

        Assert.Empty(await _db.ReadinessChecks.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Run_ProviderConfigured_StoresOnlySanitizedMetadata()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var device = SeedOnlineDevice();
        var handler = new RunReadinessCheckHandler(factory, _secrets);

        var run = await handler.HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);

        // §10.6.1: the live probe runs on the credential-owning device, so a fully configured
        // connection records the Checking state and queues exactly one command instead of the
        // server claiming reachability on its own.
        Assert.Equal(ReadinessStatus.Checking, run.Value!.Status);
        Assert.False(run.Value.Stale);
        var command = await _db.WorkstationCommands.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(WorkstationCommandKind.ProviderReadinessProbe, command.Kind);
        Assert.Equal(device.Id, command.DeviceId);
        Assert.Equal(_ownerId, command.RequestedByUserId);

        var row = await _db.ReadinessChecks.SingleAsync(
            TestContext.Current.CancellationToken);
        Assert.Equal(connection.Id, row.TargetId);
        Assert.Equal(_ownerId, row.UserId);
        Assert.Equal(ReadinessConsent.CurrentVersion, row.ConsentVersion);
        Assert.Equal(64, row.ConfigFingerprint.Length);
        Assert.All(row.ConfigFingerprint, c => Assert.True(char.IsAsciiHexDigit(c)));
        // Sanitization gate: the stored row must not carry the endpoint or the model id as
        // plaintext metadata (§10.6). The row exposes only scalars, so the hex-shape assertion
        // above is what proves a hash was stored instead of raw configuration.
        Assert.DoesNotContain("example.invalid", JsonSerializer.Serialize(row), StringComparison.Ordinal);
        Assert.DoesNotContain("gpt-test", JsonSerializer.Serialize(row), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_MissingCredential_IsNotConfigured()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = AgentProviderConnection.Create(
            _ownerId, "openai", "gpt-test", "https://example.invalid/v1", null);
        _db.AgentProviderConnections.Add(connection);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.NotConfigured, run.Value!.Status);
        Assert.Equal(ReadinessReason.CredentialMissing, run.Value.Reason);
    }

    [Fact]
    public async Task Run_WithinCooldown_ReturnsRecordedResultWithoutSecondRun()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var handler = new RunReadinessCheckHandler(factory, _secrets);
        var command = new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion);

        var first = await handler.HandleAsync(command, TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        var second = await handler.HandleAsync(command, TestContext.Current.CancellationToken);
        Assert.True(second.Success, second.Error);
        Assert.Equal(first.Value!.TestedAt, second.Value!.TestedAt);
        Assert.Equal(1, await _db.ReadinessChecks.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Run_ChangedConfigWithinCooldown_IsRateLimitedInsteadOfReplayingSuccess()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var handler = new RunReadinessCheckHandler(factory, _secrets);
        var command = new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion);

        var first = await handler.HandleAsync(command, TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        connection.Update("gpt-test-pro", null, null);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The cooldown still suppresses a fresh evaluation, but the stored result no longer
        // matches the configuration, so the run reports the suppression instead of replaying
        // the stale row as a success the user cannot distinguish from a real run.
        var second = await handler.HandleAsync(command, TestContext.Current.CancellationToken);
        Assert.False(second.Success);
        Assert.Equal(ReadinessReason.RateLimited.ToString(), second.Error);
        Assert.Equal(first.Value!.TestedAt, await _db.ReadinessChecks
            .Where(row => row.TargetId == connection.Id)
            .Select(row => row.TestedAt)
            .SingleAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Evaluate_MarksStaleWhenConfigurationChangesAfterTheRun()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);

        connection.Update("gpt-test-pro", null, null);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluate = await new EvaluateReadinessQueryHandler(factory, _secrets).HandleAsync(
            new EvaluateReadinessQuery(Actor(_ownerId), null), TestContext.Current.CancellationToken);
        Assert.True(evaluate.Success, evaluate.Error);
        var item = Assert.Single(evaluate.Value!.Items,
            entry => entry.TargetKind == ReadinessTargetKind.AgentProviderConnection);
        Assert.True(item.Stale);
    }

    [Fact]
    public async Task Evaluate_ListsOnlyTheActorsOwnRows()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);

        var other = SeedUser("readiness-other");
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, other, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluate = await new EvaluateReadinessQueryHandler(factory, _secrets).HandleAsync(
            new EvaluateReadinessQuery(Actor(other), null), TestContext.Current.CancellationToken);
        Assert.True(evaluate.Success, evaluate.Error);
        Assert.DoesNotContain(evaluate.Value!.Items,
            entry => entry.TargetKind == ReadinessTargetKind.AgentProviderConnection
                && entry.TargetId == connection.Id);
    }

    [Fact]
    public async Task Run_McpWithoutReadAccess_IsForbidden()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_outsiderId), ReadinessTargetKind.ProjectMcp, _projectId,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.False(run.Success);
    }

    [Fact]
    public async Task Run_McpWithoutServers_IsNotConfigured()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_memberId), ReadinessTargetKind.ProjectMcp, _projectId,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.NotConfigured, run.Value!.Status);
        Assert.Equal(ReadinessReason.NoEnabledServer, run.Value.Reason);
    }

    [Fact]
    public async Task Run_McpWithMasterSwitchOff_IsBlockedByPolicy()
    {
        var factory = HandlerSqlite.Factory(_connection);
        SeedMcpServers(new McpServerConfiguration(
            "context7", "http", Endpoint: "https://mcp.context7.com/mcp"));
        var device = DaemonDevice.Create("readiness-device", _ownerId, "fp", "th", "tp");
        device.Heartbeat(workstationJson: "{\"allowProjectMcpServers\": false}");
        _db.DaemonDevices.Add(device);
        _db.ProjectRuntimes.Add(ProjectRuntime.Create(_projectId, device.Id, "C:\\roots\\readiness"));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_memberId), ReadinessTargetKind.ProjectMcp, _projectId,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.BlockedByPolicy, run.Value!.Status);
        Assert.Equal(ReadinessReason.MasterSwitchOff, run.Value.Reason);
    }

    [Fact]
    public async Task Run_McpServersWithoutWorkstationFacts_IsUnavailableNotBlocked()
    {
        var factory = HandlerSqlite.Factory(_connection);
        SeedMcpServers(new McpServerConfiguration(
            "context7", "http", Endpoint: "https://mcp.context7.com/mcp"));

        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_memberId), ReadinessTargetKind.ProjectMcp, _projectId,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);
        Assert.Equal(ReadinessStatus.Unavailable, run.Value!.Status);
        Assert.Equal(ReadinessReason.WorkstationNotReported, run.Value.Reason);
    }

    [Fact]
    public async Task Run_McpCooldownAfterRevokedAccess_IsForbidden()
    {
        var factory = HandlerSqlite.Factory(_connection);
        SeedMcpServers(new McpServerConfiguration(
            "context7", "http", Endpoint: "https://mcp.context7.com/mcp"));
        var handler = new RunReadinessCheckHandler(factory, _secrets);
        var command = new RunReadinessCheckCommand(
            Actor(_memberId), ReadinessTargetKind.ProjectMcp, _projectId,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion);

        var first = await handler.HandleAsync(command, TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var membership = await _db.ProjectMembers.SingleAsync(
            member => member.ProjectId == _projectId && member.UserId == _memberId,
            TestContext.Current.CancellationToken);
        _db.ProjectMembers.Remove(membership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The rate-limit path must not disclose the stored result once access is revoked.
        var second = await handler.HandleAsync(command, TestContext.Current.CancellationToken);
        Assert.False(second.Success);
    }

    [Fact]
    public async Task Evaluate_ProjectIdAfterStoredRun_ListsSingleConsistentEntry()
    {
        var factory = HandlerSqlite.Factory(_connection);
        SeedMcpServers(new McpServerConfiguration(
            "context7", "http", Endpoint: "https://mcp.context7.com/mcp"));
        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_memberId), ReadinessTargetKind.ProjectMcp, _projectId,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);

        var evaluate = await new EvaluateReadinessQueryHandler(factory, _secrets).HandleAsync(
            new EvaluateReadinessQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken);
        Assert.True(evaluate.Success, evaluate.Error);
        var items = evaluate.Value!.Items
            .Where(entry => entry.TargetKind == ReadinessTargetKind.ProjectMcp
                && entry.TargetId == _projectId)
            .ToList();
        Assert.Single(items);
        Assert.Equal(run.Value!.TestedAt, items[0].TestedAt);
    }

    [Fact]
    public async Task Evaluate_MissingProviderTarget_RowIsSkipped()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var connection = SeedConnection("openai", "gpt-test");
        var run = await new RunReadinessCheckHandler(factory, _secrets).HandleAsync(new RunReadinessCheckCommand(
            Actor(_ownerId), ReadinessTargetKind.AgentProviderConnection, connection.Id,
            ConsentConfirmed: true, ConsentVersion: ReadinessConsent.CurrentVersion),
            TestContext.Current.CancellationToken);
        Assert.True(run.Success, run.Error);

        _db.AgentProviderConnections.Remove(connection);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluate = await new EvaluateReadinessQueryHandler(factory, _secrets).HandleAsync(
            new EvaluateReadinessQuery(Actor(_ownerId), null),
            TestContext.Current.CancellationToken);
        Assert.True(evaluate.Success, evaluate.Error);
        Assert.DoesNotContain(evaluate.Value!.Items,
            entry => entry.TargetKind == ReadinessTargetKind.AgentProviderConnection
                && entry.TargetId == connection.Id);
    }

    private void SeedMcpServers(params McpServerConfiguration[] servers)
    {
        var project = _db.Projects.Single(row => row.Id == _projectId);
        project.SetMcpServersCipher(_secrets.Seal(JsonSerializer.Serialize(servers)));
        _db.SaveChanges();
    }

    private AgentProviderConnection SeedConnection(string providerId, string modelId)
    {
        var connection = AgentProviderConnection.Create(
            _ownerId, providerId, modelId, "https://example.invalid/v1", "v2:cipher-placeholder");
        _db.AgentProviderConnections.Add(connection);
        _db.SaveChanges();
        return connection;
    }

    private DaemonDevice SeedOnlineDevice()
    {
        var device = DaemonDevice.Create("probe-device", _ownerId, "fp", "th", "tp");
        device.Heartbeat();
        _db.DaemonDevices.Add(device);
        _db.SaveChanges();
        return device;
    }

    private Guid SeedUser(string login)
    {
        var user = User.Create(login, $"{login}@beacon.local", "hash");
        _db.Users.Add(user);
        _db.SaveChanges();
        return user.Id;
    }

    private static ActorContext Actor(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
}