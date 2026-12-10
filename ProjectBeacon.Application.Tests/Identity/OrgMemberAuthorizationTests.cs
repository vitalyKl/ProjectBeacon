namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Identity;
using Application.Persistence;
using Infrastructure.Audit;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class OrgMemberAuthorizationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public OrgMemberAuthorizationTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private IBeaconDbFactory Factory(Guid orgId)
    {
        var tenant = new TenantContext();
        tenant.Assign(null, orgId, unscoped: false);
        return HandlerSqlite.Factory(_connection, tenant);
    }

    private static ActorContext Human(Guid userId, Guid orgId) =>
        new(ActorType.Human, userId, false, null, null, null, orgId, ApiTokenCapability.None);


    [Fact]
    public async Task ListOrgsHandler_UsesExactMembershipWithoutProjectTenantScope()
    {
        var org = Org.Create("Member-only organization");
        var unrelatedOrg = Org.Create("Unrelated organization");
        var member = User.Create("member-without-project", "member-without-project@example.test", "hash");
        var outsider = User.Create("unrelated-user", "unrelated-user@example.test", "hash");
        _db.Orgs.AddRange(org, unrelatedOrg);
        _db.Users.AddRange(member, outsider);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, member.Id, MemberRole.Member),
            OrgMember.Create(unrelatedOrg.Id, outsider.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var noTenant = new TenantContext();
        noTenant.Assign(null, null, unscoped: false);
        var factory = HandlerSqlite.Factory(_connection, noTenant);
        var handler = new ListOrgsHandler(factory);

        var result = await handler.HandleAsync(
            new ListOrgsCommand(new ListOrgsRequest(), Human(member.Id, org.Id)),
            TestContext.Current.CancellationToken);
        var outsiderResult = await handler.HandleAsync(
            new ListOrgsCommand(new ListOrgsRequest(), Human(Guid.NewGuid(), org.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var listed = Assert.Single(result.Value!);
        Assert.Equal(org.Id, listed.Id);
        Assert.Equal("Member-only organization", listed.Name);
        Assert.Empty(outsiderResult.Value!);
    }

    [Fact]
    public async Task RemoveOrgMember_MemberWithoutProjectTenantCanSelfLeave()
    {
        var org = Org.Create("Member-only self-leave organization");
        var owner = User.Create("org-owner-for-leave", "org-owner-for-leave@example.test", "hash");
        var member = User.Create("org-member-for-leave", "org-member-for-leave@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.AddRange(owner, member);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, owner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var noTenant = new TenantContext();
        noTenant.Assign(null, null, unscoped: false);
        var factory = HandlerSqlite.Factory(_connection, noTenant);
        var handler = new RemoveOrgMemberHandler(factory, new AuthorizationService());

        var left = await handler.HandleAsync(
            new RemoveOrgMemberCommand(
                new RemoveOrgMemberRequest(org.Id, member.Id),
                Human(member.Id, org.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(left.Success, left.Error);
        Assert.False(await _db.OrgMembers.AnyAsync(
            item => item.OrgId == org.Id && item.UserId == member.Id,
            TestContext.Current.CancellationToken));
    }


    [Fact]
    public async Task ListOrgMembers_AllowsOwnerAndAdmin_ButDeniesOrdinaryMembersAndOutsiders()
    {
        var org = Org.Create("Roster organization");
        var otherOrg = Org.Create("Unrelated organization");
        var owner = User.Create("org-owner", "org-owner@example.test", "hash");
        var admin = User.Create("org-admin", "org-admin@example.test", "hash");
        var member = User.Create("org-member", "org-member@example.test", "hash");
        var outsider = User.Create("org-outsider", "org-outsider@example.test", "hash");
        _db.Orgs.AddRange(org, otherOrg);
        _db.Users.AddRange(owner, admin, member, outsider);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, owner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, admin.Id, MemberRole.Admin),
            OrgMember.Create(org.Id, member.Id, MemberRole.Member),
            OrgMember.Create(otherOrg.Id, outsider.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListOrgMembersHandler(Factory(org.Id), new AuthorizationService());
        var ownerResult = await handler.HandleAsync(
            new ListOrgMembersCommand(new ListOrgMembersRequest(org.Id), Human(owner.Id, org.Id)),
            TestContext.Current.CancellationToken);
        var adminResult = await handler.HandleAsync(
            new ListOrgMembersCommand(new ListOrgMembersRequest(org.Id), Human(admin.Id, org.Id)),
            TestContext.Current.CancellationToken);
        var memberResult = await handler.HandleAsync(
            new ListOrgMembersCommand(new ListOrgMembersRequest(org.Id), Human(member.Id, org.Id)),
            TestContext.Current.CancellationToken);
        var outsiderResult = await handler.HandleAsync(
            new ListOrgMembersCommand(new ListOrgMembersRequest(org.Id), Human(outsider.Id, otherOrg.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(ownerResult.Success, ownerResult.Error);
        Assert.True(adminResult.Success, adminResult.Error);
        Assert.Equal(3, ownerResult.Value!.Count);
        Assert.Contains(ownerResult.Value, item => item.Email == member.Email);
        Assert.False(memberResult.Success);
        Assert.Equal(ErrorKind.Forbidden, memberResult.Kind);
        Assert.False(outsiderResult.Success);
        Assert.Equal(ErrorKind.Forbidden, outsiderResult.Kind);
    }

    [Fact]
    public async Task ChangeOrgMemberRole_AdminCanManageMemberAndAdmin_ButCannotChangeOwnerRole()
    {
        var org = Org.Create("Role management organization");
        var owner = User.Create("role-owner", "role-owner@example.test", "hash");
        var admin = User.Create("role-admin", "role-admin@example.test", "hash");
        var member = User.Create("role-member", "role-member@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.AddRange(owner, admin, member);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, owner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, admin.Id, MemberRole.Admin),
            OrgMember.Create(org.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeOrgMemberRoleHandler(
            Factory(org.Id), new AuthorizationService(), new EfAuditWriter());

        var adminPromotion = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(org.Id, member.Id, MemberRole.Admin),
                Human(admin.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(adminPromotion.Success, adminPromotion.Error);
        Assert.Equal(MemberRole.Admin, adminPromotion.Value!.Role);

        var adminOwnerGrant = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(org.Id, member.Id, MemberRole.Owner),
                Human(admin.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(adminOwnerGrant.Success);
        Assert.Equal(ErrorKind.Forbidden, adminOwnerGrant.Kind);

        var adminOwnerDemotion = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(org.Id, owner.Id, MemberRole.Member),
                Human(admin.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(adminOwnerDemotion.Success);
        Assert.Equal(ErrorKind.Forbidden, adminOwnerDemotion.Kind);

        var ownerGrant = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(org.Id, member.Id, MemberRole.Owner),
                Human(owner.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(ownerGrant.Success, ownerGrant.Error);
        Assert.Equal(MemberRole.Owner, ownerGrant.Value!.Role);
    }

    [Fact]
    public async Task ChangeOrgMemberRole_CannotDemoteLastActiveOwner()
    {
        var org = Org.Create("Last owner role organization");
        var owner = User.Create("last-owner", "last-owner@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(owner);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeOrgMemberRoleHandler(Factory(org.Id), new AuthorizationService());
        var denied = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(org.Id, owner.Id, MemberRole.Admin),
                Human(owner.Id, org.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Conflict, denied.Kind);
        Assert.Equal(MemberRole.Owner, (await _db.OrgMembers.SingleAsync(
            item => item.OrgId == org.Id && item.UserId == owner.Id,
            TestContext.Current.CancellationToken)).Role);
    }

    [Fact]
    public async Task ChangeOrgMemberRole_CannotPromoteDisabledAccountToOwner()
    {
        var org = Org.Create("Disabled owner organization");
        var owner = User.Create("active-owner", "active-owner@example.test", "hash");
        var disabled = User.Create("disabled-member", "disabled-member@example.test", "hash");
        disabled.Disable(DateTime.UtcNow);
        _db.Orgs.Add(org);
        _db.Users.AddRange(owner, disabled);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, owner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, disabled.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeOrgMemberRoleHandler(Factory(org.Id), new AuthorizationService());
        var denied = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(org.Id, disabled.Id, MemberRole.Owner),
                Human(owner.Id, org.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Conflict, denied.Kind);
        Assert.Equal(MemberRole.Member, (await _db.OrgMembers.SingleAsync(
            item => item.OrgId == org.Id && item.UserId == disabled.Id,
            TestContext.Current.CancellationToken)).Role);
    }

    [Fact]
    public async Task RemoveOrgMember_AdminCanRemoveMember_ButNotOwner()
    {
        var org = Org.Create("Membership removal organization");
        var owner = User.Create("remove-owner", "remove-owner@example.test", "hash");
        var admin = User.Create("remove-admin", "remove-admin@example.test", "hash");
        var member = User.Create("remove-member", "remove-member@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.AddRange(owner, admin, member);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, owner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, admin.Id, MemberRole.Admin),
            OrgMember.Create(org.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new RemoveOrgMemberHandler(
            Factory(org.Id), new AuthorizationService(), new Infrastructure.Audit.EfAuditWriter());
        var denied = await handler.HandleAsync(
            new RemoveOrgMemberCommand(
                new RemoveOrgMemberRequest(org.Id, owner.Id),
                Human(admin.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);

        var removed = await handler.HandleAsync(
            new RemoveOrgMemberCommand(
                new RemoveOrgMemberRequest(org.Id, member.Id),
                Human(admin.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(removed.Success, removed.Error);
        Assert.False(await _db.OrgMembers.AnyAsync(
            item => item.OrgId == org.Id && item.UserId == member.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RemoveOrgMember_OwnerCanSelfLeaveWhenAnotherActiveOwnerRemains()
    {
        var org = Org.Create("Owner self leave organization");
        var firstOwner = User.Create("first-self-leave-owner", "first-self-leave-owner@example.test", "hash");
        var secondOwner = User.Create("second-self-leave-owner", "second-self-leave-owner@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.AddRange(firstOwner, secondOwner);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, firstOwner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, secondOwner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new RemoveOrgMemberHandler(Factory(org.Id), new AuthorizationService());
        var left = await handler.HandleAsync(
            new RemoveOrgMemberCommand(
                new RemoveOrgMemberRequest(org.Id, firstOwner.Id),
                Human(firstOwner.Id, org.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(left.Success, left.Error);
        Assert.False(await _db.OrgMembers.AnyAsync(
            item => item.OrgId == org.Id && item.UserId == firstOwner.Id,
            TestContext.Current.CancellationToken));
        Assert.True(await _db.OrgMembers.AnyAsync(
            item => item.OrgId == org.Id && item.UserId == secondOwner.Id
                && item.Role == MemberRole.Owner,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RemoveOrgMember_AllowsMemberSelfLeave_ButPreventsLastOwnerLeaving()
    {
        var org = Org.Create("Self leave organization");
        var owner = User.Create("self-leave-owner", "self-leave-owner@example.test", "hash");
        var member = User.Create("self-leave-member", "self-leave-member@example.test", "hash");
        var project = Project.Create("Directly assigned project", null, org.Id);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.AddRange(owner, member);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, owner.Id, MemberRole.Owner),
            OrgMember.Create(org.Id, member.Id, MemberRole.Member));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new RemoveOrgMemberHandler(Factory(org.Id), new AuthorizationService());
        var memberLeft = await handler.HandleAsync(
            new RemoveOrgMemberCommand(
                new RemoveOrgMemberRequest(org.Id, member.Id),
                Human(member.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(memberLeft.Success, memberLeft.Error);
        Assert.False(await _db.OrgMembers.AnyAsync(
            item => item.OrgId == org.Id && item.UserId == member.Id,
            TestContext.Current.CancellationToken));
        // Direct project membership is a separate scope and is not silently cascaded
        // by leaving the organization.
        Assert.True(await _db.ProjectMembers.AnyAsync(
            item => item.ProjectId == project.Id && item.UserId == member.Id,
            TestContext.Current.CancellationToken));

        var ownerLeft = await handler.HandleAsync(
            new RemoveOrgMemberCommand(
                new RemoveOrgMemberRequest(org.Id, owner.Id),
                Human(owner.Id, org.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(ownerLeft.Success);
        Assert.Equal(ErrorKind.Conflict, ownerLeft.Kind);
        Assert.True(await _db.OrgMembers.AnyAsync(
            item => item.OrgId == org.Id && item.UserId == owner.Id,
            TestContext.Current.CancellationToken));
    }
}
