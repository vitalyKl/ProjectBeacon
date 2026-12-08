namespace ProjectBeacon.Worker.Tests;

using Domain.Common;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ProjectBeacon.Worker.Services;

public class ExpiredRecordsCleanupServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public ExpiredRecordsCleanupServiceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(_connection).Options;
        _db = new BeaconDbContext(options);
        _unscoped = TenantScope.EnterUnscoped();
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        _unscoped.Dispose();
    }

    private static ExpiredRecordsCleanupService CreateService(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(connection).Options;
        var factory = new BeaconDbFactory(options, null);
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<BeaconDbContext>>(factory);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        return new ExpiredRecordsCleanupService(scopeFactory, NullLogger<ExpiredRecordsCleanupService>.Instance);
    }

    [Fact]
    public async Task NoExpiredRecords_ReturnsZero()
    {
        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, result);
    }

    [Fact]
    public async Task ExpiredUserSession_Deactivated()
    {
        var user = User.Create("user1", "user1@test.com", "hash");
        _db.Users.Add(user);
        var session = UserSession.Create(user.Id, "127.0.0.1", null, TimeSpan.FromHours(-1));
        _db.Sessions.Add(session);
        _db.SaveChanges();

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var reloaded = await _db.Sessions.AsNoTracking().FirstAsync(s => s.Id == session.Id, TestContext.Current.CancellationToken);
        Assert.False(reloaded.IsActive);
    }

    [Fact]
    public async Task ActiveUserSession_Untouched()
    {
        var user = User.Create("user2", "user2@test.com", "hash");
        _db.Users.Add(user);
        var session = UserSession.Create(user.Id, "127.0.0.1");
        _db.Sessions.Add(session);
        _db.SaveChanges();

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        var reloaded = await _db.Sessions.AsNoTracking().FirstAsync(s => s.Id == session.Id, TestContext.Current.CancellationToken);
        Assert.True(reloaded.IsActive);
    }

    [Fact]
    public async Task ExpiredApiToken_Deleted()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var project = Project.Create("Test Project", null, org.Id);
        _db.Projects.Add(project);
        var token = ApiToken.Create("test", "hash123", "abc", project.Id, ApiTokenCapability.TaskRead, DateTime.UtcNow.AddHours(-1), null);
        _db.ApiTokens.Add(token);
        _db.SaveChanges();

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var remaining = await _db.ApiTokens.AsNoTracking().AnyAsync(t => t.Id == token.Id, TestContext.Current.CancellationToken);
        Assert.False(remaining);
    }

    [Fact]
    public async Task ExpiredPasswordResetToken_Deleted()
    {
        var user = User.Create("user3", "user3@test.com", "hash");
        _db.Users.Add(user);
        var token = PasswordResetToken.Create(user.Id, "hash123", TimeSpan.FromHours(-1));
        _db.PasswordResetTokens.Add(token);
        _db.SaveChanges();

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var remaining = await _db.PasswordResetTokens.AsNoTracking().AnyAsync(t => t.Id == token.Id, TestContext.Current.CancellationToken);
        Assert.False(remaining);
    }

    [Fact]
    public async Task ExpiredOrgInvite_StatusSetToExpired()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var user = User.Create("user4", "user4@test.com", "hash");
        _db.Users.Add(user);
        var invite = OrgInvite.Create(org.Id, "invitee@test.com", MemberRole.Member, user.Id, "hash123");
        _db.OrgInvites.Add(invite);
        _db.SaveChanges();

        await _db.OrgInvites
            .Where(i => i.Id == invite.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiredAt, DateTime.UtcNow.AddHours(-1)), TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var reloaded = await _db.OrgInvites.AsNoTracking().FirstAsync(i => i.Id == invite.Id, TestContext.Current.CancellationToken);
        Assert.Equal(InviteStatus.Expired, reloaded.Status);
    }

    [Fact]
    public async Task PendingOrgInvite_NotYetExpired_Untouched()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var user = User.Create("user5", "user5@test.com", "hash");
        _db.Users.Add(user);
        var invite = OrgInvite.Create(org.Id, "invitee@test.com", MemberRole.Member, user.Id, "hash123");
        _db.OrgInvites.Add(invite);
        _db.SaveChanges();

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        var reloaded = await _db.OrgInvites.AsNoTracking().FirstAsync(i => i.Id == invite.Id, TestContext.Current.CancellationToken);
        Assert.Equal(InviteStatus.Pending, reloaded.Status);
    }

    [Fact]
    public async Task ExpiredProjectInvite_StatusSetToExpired()
    {
        var org = Org.Create("Test Org");
        _db.Orgs.Add(org);
        var project = Project.Create("Test Project", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("user6", "user6@test.com", "hash");
        _db.Users.Add(user);
        var invite = ProjectInvite.Create(project.Id, "invitee@test.com", MemberRole.Member, user.Id, "hash123");
        _db.ProjectInvites.Add(invite);
        _db.SaveChanges();

        await _db.ProjectInvites
            .Where(i => i.Id == invite.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiredAt, DateTime.UtcNow.AddHours(-1)), TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var result = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(result >= 1);
        _db.ChangeTracker.Clear();
        var reloaded = await _db.ProjectInvites.AsNoTracking().FirstAsync(i => i.Id == invite.Id, TestContext.Current.CancellationToken);
        Assert.Equal(InviteStatus.Expired, reloaded.Status);
    }

    [Fact]
    public async Task ExpiredProject_IsPurgedWithReleaseAndMilestoneHistory_AfterRecoveryDeadline()
    {
        var org = Org.Create("Purge history org");
        var project = Project.Create("Expired project", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 1));
        var release = Release.Create("1.0", null, project.Id, "1.0.0", "main", 1);
        var milestone = Milestone.Create("Archived milestone", null, project.Id, 1);
        milestone.AssignRelease(release.Id);
        _db.AddRange(org, project, release, milestone);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        var purged = await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        Assert.True(purged >= 1);
        _db.ChangeTracker.Clear();
        Assert.False(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.Releases.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == release.Id, TestContext.Current.CancellationToken));
        Assert.False(await _db.Milestones.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == milestone.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProjectInsideRecoveryWindow_IsNotPurged()
    {
        var org = Org.Create("Retained project org");
        var project = Project.Create("Still recoverable", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays + 1));
        _db.AddRange(org, project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        var retained = await _db.Projects.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(retained.DeletedAtUtc);
        Assert.True(retained.PurgeAtUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task ExpiredProject_WithRequeuedActiveCommand_IsNotPurgedUntilCommandDrains()
    {
        var user = User.Create("purge-owner", "purge-owner@example.test", "hash");
        var org = Org.Create("Command retention org");
        var project = Project.Create("Command project", null, org.Id);
        project.SoftDelete(DateTime.UtcNow.AddDays(-Project.RecoveryWindowDays - 2));
        var device = DaemonDevice.Create(
            "purge-workstation",
            user.Id,
            "purge-fingerprint",
            "purge-token-hash",
            "purge-token-prefix");
        var command = WorkstationCommand.Create(
            device.Id,
            WorkstationCommandKind.InitProject,
            "{}",
            project.Id,
            user.Id);
        _db.AddRange(user, org, project, device, command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = CreateService(_connection);
        await service.RunCleanupAsync(TestContext.Current.CancellationToken);

        _db.ChangeTracker.Clear();
        Assert.True(await _db.Projects.IgnoreQueryFilters()
            .AnyAsync(item => item.Id == project.Id, TestContext.Current.CancellationToken));
        Assert.Equal(WorkstationCommandStatus.Pending, (await _db.WorkstationCommands.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == command.Id, TestContext.Current.CancellationToken)).Status);
    }

}
