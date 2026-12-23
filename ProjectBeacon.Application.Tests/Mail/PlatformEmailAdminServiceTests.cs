namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Mail;
using Application.Persistence;
using Application.Security;
using Domain.Entities.Email;
using Domain.Entities.Identity;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

public sealed class PlatformEmailAdminServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _seedDb;
    private readonly IDisposable _unscoped;
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISecretProtector _protector = TestProtectors.Dev();
    private readonly CapturingEmailSender _email = new();
    private readonly User _admin;

    public PlatformEmailAdminServiceTests()
    {
        (_connection, _seedDb, _unscoped) = HandlerSqlite.Open();
        _dbFactory = HandlerSqlite.Factory(_connection);
        _admin = User.Create("platform-admin", "platform-admin@example.test", "hash", isAdmin: true);
        _admin.BeginTotp("test-secret-cipher");
        _admin.ConfirmTotp();
        _seedDb.Users.Add(_admin);
        _seedDb.SaveChanges();
    }

    public void Dispose()
    {
        _seedDb.Dispose();
        _unscoped.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Save_EncryptsPassword_AndReadNeverReturnsIt()
    {
        var service = CreateService();
        var saved = await service.SaveAsync(new SavePlatformEmailSettingsRequest(
                true, "smtp.example.test", 587, "beacon", "beacon@example.test", true, "smtp-secret", false), AdminActor(), TestContext.Current.CancellationToken);

        Assert.True(saved.Enabled);
        Assert.True(saved.HasPassword);
        Assert.Equal("database", saved.Source);

        var tenant = GlobalTenant();
        await using var db = _dbFactory.CreateDbContext(tenant);
        var row = await db.PlatformEmailSettings.SingleAsync(
            item => item.Id == PlatformEmailSettings.SingletonId,
            TestContext.Current.CancellationToken);
        Assert.StartsWith(ISecretProtector.V2Prefix, row.PasswordCipher);
        Assert.Equal("smtp-secret", _protector.Open(row.PasswordCipher));
        Assert.DoesNotContain("smtp-secret", System.Text.Json.JsonSerializer.Serialize(saved));
    }

    [Fact]
    public async Task BlankPasswordPreservesExistingCredential_AndClearPasswordRemovesIt()
    {
        var service = CreateService();
        await service.SaveAsync(new SavePlatformEmailSettingsRequest(
                true, "smtp.example.test", 587, "beacon", "beacon@example.test", true, "secret-one", false), AdminActor(), TestContext.Current.CancellationToken);

        await service.SaveAsync(new SavePlatformEmailSettingsRequest(
                true, "smtp.example.test", 587, "beacon", "beacon@example.test", true, "", false), AdminActor(), TestContext.Current.CancellationToken);

        var tenant = GlobalTenant();
        await using (var db = _dbFactory.CreateDbContext(tenant))
        {
            var row = await db.PlatformEmailSettings.SingleAsync(
                item => item.Id == PlatformEmailSettings.SingletonId,
                TestContext.Current.CancellationToken);
            Assert.Equal("secret-one", _protector.Open(row.PasswordCipher));
        }

        await service.SaveAsync(new SavePlatformEmailSettingsRequest(
                true, "smtp.example.test", 587, "beacon", "beacon@example.test", true, "", true), AdminActor(), TestContext.Current.CancellationToken);

        await using var verifyDb = _dbFactory.CreateDbContext(tenant);
        var cleared = await verifyDb.PlatformEmailSettings.SingleAsync(
            item => item.Id == PlatformEmailSettings.SingletonId,
            TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, cleared.PasswordCipher);
        Assert.False((await service.GetAsync(AdminActor(), TestContext.Current.CancellationToken)).HasPassword);
    }

    [Fact]
    public async Task EnvironmentFallback_AuthenticatedPort25StillRequiresStartTls()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MAIL:Host"] = "smtp.example.test",
                ["MAIL:Port"] = "25",
                ["MAIL:User"] = "beacon",
                ["MAIL:Password"] = "secret",
                ["MAIL:From"] = "beacon@example.test"
            })
            .Build();
        var service = new PlatformEmailAdminService(
            _dbFactory, _protector, _email, configuration);

        var settings = await service.GetAsync(AdminActor(), TestContext.Current.CancellationToken);

        Assert.Equal("environment", settings.Source);
        Assert.True(settings.Enabled);
        Assert.True(settings.UseStartTls);
        Assert.True(settings.HasPassword);
    }

    [Fact]
    public async Task ReadingSettingsAndDeliveryHistory_RequiresPersistedOperatorPermission()
    {
        var service = CreateService();
        var nonOperator = User.Create("plain-user", "plain-user@example.test", "hash");
        _seedDb.Users.Add(nonOperator);
        await _seedDb.SaveChangesAsync(TestContext.Current.CancellationToken);

        // A forged ticket claim is not enough: the current persisted account must still be an operator.
        var forgedAdminActor = new ActorContext(
            ActorType.Human, nonOperator.Id, true, null, null, null, null, ApiTokenCapability.None);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetAsync(forgedAdminActor, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListRecentAsync(forgedAdminActor, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConnectionCheckAndTestMessageUseSeparateActions()
    {
        var service = CreateService();
        await service.SaveAsync(new SavePlatformEmailSettingsRequest(
                true, "smtp.example.test", 587, "beacon", "beacon@example.test", true, "smtp-secret", false), AdminActor(), TestContext.Current.CancellationToken);

        await service.TestConnectionAsync(AdminActor(), TestContext.Current.CancellationToken);
        await service.SendTestAsync("operator@example.test", AdminActor(), TestContext.Current.CancellationToken);

        Assert.Equal(1, _email.ConnectionTests);
        Assert.Single(_email.Sent);
        Assert.Equal("ProjectBeacon SMTP test", _email.Sent[0].Subject);
    }

    [Fact]
    public async Task Save_RejectsOperatorWithoutRecentStepUp()
    {
        var actor = AdminActor() with { OperatorElevatedUntilUtc = null };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => CreateService().SaveAsync(new SavePlatformEmailSettingsRequest(
                true, "smtp.example.test", 587, "beacon", "beacon@example.test", true, "secret", false), actor, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RecentDeliveryHistoryContainsOnlyMetadata()
    {
        var service = CreateService();
        _seedDb.EmailDeliveryLogs.Add(EmailDeliveryLog.Create(
            DateTime.UtcNow, "operator@example.test", "smtp_test", "Sent"));
        await _seedDb.SaveChangesAsync(TestContext.Current.CancellationToken);

        var history = await service.ListRecentAsync(AdminActor(), TestContext.Current.CancellationToken);
        Assert.Single(history);
        Assert.Equal("operator@example.test", history[0].Recipient);
        Assert.Equal("smtp_test", history[0].Purpose);
        Assert.Equal("Sent", history[0].Status);
    }

    private PlatformEmailAdminService CreateService()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        return new PlatformEmailAdminService(_dbFactory, _protector, _email, configuration);
    }

    private ActorContext AdminActor() =>
        new(
            ActorType.Human,
            _admin.Id,
            true,
            null,
            null,
            null,
            null,
            ApiTokenCapability.None,
            DateTimeOffset.UtcNow.AddMinutes(5));

    private static TenantContext GlobalTenant()
    {
        var tenant = new TenantContext();
        tenant.Assign(null, null, unscoped: true);
        return tenant;
    }
}
