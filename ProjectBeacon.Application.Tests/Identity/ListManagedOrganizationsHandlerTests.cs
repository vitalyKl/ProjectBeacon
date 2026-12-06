namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Identity;
using Domain.Entities.Identity;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ListManagedOrganizationsHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public ListManagedOrganizationsHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task List_ReturnsOnlyActiveOrganizationsWhereHumanIsOwnerOrAdmin()
    {
        var user = User.Create("multi-org-owner", "multi-org-owner@example.test", "hash");
        var otherUser = User.Create("other", "other@example.test", "hash");
        var ownerOrg = Org.Create("Owned organization");
        var adminOrg = Org.Create("Managed organization");
        var memberOrg = Org.Create("Member-only organization");
        var suspendedOrg = Org.Create("Suspended organization");
        suspendedOrg.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);

        _db.Users.AddRange(user, otherUser);
        _db.Orgs.AddRange(ownerOrg, adminOrg, memberOrg, suspendedOrg);
        _db.OrgMembers.AddRange(
            OrgMember.Create(ownerOrg.Id, user.Id, MemberRole.Owner),
            OrgMember.Create(adminOrg.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(memberOrg.Id, user.Id, MemberRole.Member),
            OrgMember.Create(suspendedOrg.Id, user.Id, MemberRole.Owner),
            OrgMember.Create(ownerOrg.Id, otherUser.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = Human(user.Id);
        var handler = new ListManagedOrganizationsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(
            new ListManagedOrganizationsCommand(actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.Value!.Count);
        Assert.Contains(result.Value, org => org.Id == ownerOrg.Id && org.Name == "Owned organization");
        Assert.Contains(result.Value, org => org.Id == adminOrg.Id && org.Name == "Managed organization");
        Assert.DoesNotContain(result.Value, org => org.Id == memberOrg.Id);
        Assert.DoesNotContain(result.Value, org => org.Id == suspendedOrg.Id);
    }

    [Fact]
    public async Task List_RejectsApiTokenAndDeviceActors()
    {
        var handler = new ListManagedOrganizationsHandler(HandlerSqlite.Factory(_connection));
        var apiToken = new ActorContext(
            ActorType.ApiToken, Guid.NewGuid(), false, null, null, null, null, ApiTokenCapability.TaskRead);
        var device = new ActorContext(
            ActorType.Device, null, false, Guid.NewGuid(), null, null, null, ApiTokenCapability.None);

        var tokenResult = await handler.HandleAsync(
            new ListManagedOrganizationsCommand(apiToken),
            TestContext.Current.CancellationToken);
        var deviceResult = await handler.HandleAsync(
            new ListManagedOrganizationsCommand(device),
            TestContext.Current.CancellationToken);

        Assert.False(tokenResult.Success);
        Assert.Equal(ErrorKind.Forbidden, tokenResult.Kind);
        Assert.False(deviceResult.Success);
        Assert.Equal(ErrorKind.Forbidden, deviceResult.Kind);
    }

    [Fact]
    public async Task SystemAdmin_CanListAllActiveOrganizationsWithoutMembershipRows()
    {
        var orgA = Org.Create("Admin visible A");
        var orgB = Org.Create("Admin visible B");
        orgB.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        _db.Orgs.AddRange(orgA, orgB);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var admin = new ActorContext(
            ActorType.Human, Guid.NewGuid(), true, null, null, null, null, ApiTokenCapability.None);
        var handler = new ListManagedOrganizationsHandler(HandlerSqlite.Factory(_connection));

        var result = await handler.HandleAsync(
            new ListManagedOrganizationsCommand(admin),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Single(result.Value!);
        Assert.Equal(orgA.Id, result.Value![0].Id);
    }

    private static ActorContext Human(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
}
