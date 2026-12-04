namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Projects;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Audit;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class ProjectMemberRoleChangeTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly IAuthorizationService _authorization = new AuthorizationService();

    public ProjectMemberRoleChangeTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private IBeaconDbFactory Factory(Project project)
    {
        var tenant = new TenantContext();
        tenant.Assign(project.Id, project.OrgId, unscoped: false);
        return HandlerSqlite.Factory(_connection, tenant);
    }

    private static ActorContext Human(Guid userId, Guid projectId) =>
        new(
            ActorType.Human,
            userId,
            false,
            null,
            null,
            projectId,
            null,
            ApiTokenCapability.None);

    [Fact]
    public async Task AdminCanChangeMemberAndAdminRolesButCannotGrantOrDemoteOwner()
    {
        var org = Org.Create("Project role change organization");
        var project = Project.Create("Role-managed project", null, org.Id);
        var owner = User.Create("role-change-owner", "role-change-owner@example.test", "hash");
        var admin = User.Create("role-change-admin", "role-change-admin@example.test", "hash");
        var member = User.Create("role-change-member", "role-change-member@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.AddRange(owner, admin, member);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
            ProjectMember.Create(project.Id, admin.Id, MemberRole.Admin),
            ProjectMember.Create(project.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeProjectMemberRoleHandler(
            Factory(project), _authorization, new EfAuditWriter());

        var promoted = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, member.Id, MemberRole.Admin),
                Human(admin.Id, project.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(promoted.Success, promoted.Error);
        Assert.Equal(MemberRole.Admin, promoted.Value!.Role);

        var ownerGrant = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, member.Id, MemberRole.Owner),
                Human(admin.Id, project.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(ownerGrant.Success);
        Assert.Equal(ErrorKind.Forbidden, ownerGrant.Kind);

        var ownerDemotion = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, owner.Id, MemberRole.Member),
                Human(admin.Id, project.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(ownerDemotion.Success);
        Assert.Equal(ErrorKind.Forbidden, ownerDemotion.Kind);

        var roleEvent = await _db.AuditEvents.SingleAsync(
            item => item.Action == "project.member.role_changed"
                && item.ProjectId == project.Id
                && item.TargetId == promoted.Value.Id.ToString(),
            TestContext.Current.CancellationToken);
        Assert.Equal(org.Id, roleEvent.OrgId);
        Assert.Contains("Member", roleEvent.DetailsJson);
        Assert.Contains("Admin", roleEvent.DetailsJson);

        var ownerTransferGrant = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, member.Id, MemberRole.Owner),
                Human(owner.Id, project.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(ownerTransferGrant.Success, ownerTransferGrant.Error);
        Assert.Equal(MemberRole.Owner, ownerTransferGrant.Value!.Role);

        // A second direct Owner now exists, so the first Owner can transfer ownership
        // by changing the second Owner back to Admin.
        var transferBack = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, member.Id, MemberRole.Admin),
                Human(owner.Id, project.Id)),
            TestContext.Current.CancellationToken);
        Assert.True(transferBack.Success, transferBack.Error);
        Assert.Equal(MemberRole.Admin, transferBack.Value!.Role);
    }

    [Fact]
    public async Task ProjectOwnerCannotDemoteTheLastProjectOwner()
    {
        var org = Org.Create("Last project owner organization");
        var project = Project.Create("Last-owner project", null, org.Id);
        var owner = User.Create("last-project-owner", "last-project-owner@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(owner);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeProjectMemberRoleHandler(Factory(project), _authorization);
        var denied = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, owner.Id, MemberRole.Admin),
                Human(owner.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Conflict, denied.Kind);
        Assert.Equal(MemberRole.Owner, await _db.ProjectMembers
            .AsNoTracking()
            .Where(item => item.ProjectId == project.Id && item.UserId == owner.Id)
            .Select(item => item.Role)
            .SingleAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DisabledAccountCannotBePromotedToProjectOwner()
    {
        var org = Org.Create("Disabled project member organization");
        var project = Project.Create("Disabled-member project", null, org.Id);
        var owner = User.Create("active-project-owner", "active-project-owner@example.test", "hash");
        var disabled = User.Create("disabled-project-member", "disabled-project-member@example.test", "hash");
        disabled.Disable(DateTime.UtcNow);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.AddRange(owner, disabled);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
            ProjectMember.Create(project.Id, disabled.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeProjectMemberRoleHandler(Factory(project), _authorization);
        var denied = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, disabled.Id, MemberRole.Owner),
                Human(owner.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Conflict, denied.Kind);
        Assert.Equal(MemberRole.Member, await _db.ProjectMembers
            .AsNoTracking()
            .Where(item => item.ProjectId == project.Id && item.UserId == disabled.Id)
            .Select(item => item.Role)
            .SingleAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OrganizationOwnerCanTransferProjectOwnerDespiteLowerDirectProjectRole()
    {
        var org = Org.Create("Inherited project role organization");
        var project = Project.Create("Inherited project role", null, org.Id);
        var orgOwner = User.Create("inherited-role-owner", "inherited-role-owner@example.test", "hash");
        var target = User.Create("inherited-role-target", "inherited-role-target@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.AddRange(orgOwner, target);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, orgOwner.Id, MemberRole.Owner));
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, orgOwner.Id, MemberRole.Member),
            ProjectMember.Create(project.Id, target.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeProjectMemberRoleHandler(Factory(project), _authorization);
        var promoted = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(project.Id, target.Id, MemberRole.Owner),
                Human(orgOwner.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(promoted.Success, promoted.Error);
        Assert.Equal(MemberRole.Owner, promoted.Value!.Role);
    }

    [Fact]
    public async Task RoleChangeCannotBeAppliedOutsideTheActorsProjectScope()
    {
        var orgA = Org.Create("Role scope organization A");
        var orgB = Org.Create("Role scope organization B");
        var projectA = Project.Create("Role scope project A", null, orgA.Id);
        var projectB = Project.Create("Role scope project B", null, orgB.Id);
        var ownerA = User.Create("role-scope-owner-a", "role-scope-owner-a@example.test", "hash");
        var memberB = User.Create("role-scope-member-b", "role-scope-member-b@example.test", "hash");
        _db.Orgs.AddRange(orgA, orgB);
        _db.Projects.AddRange(projectA, projectB);
        _db.Users.AddRange(ownerA, memberB);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(projectA.Id, ownerA.Id, MemberRole.Owner),
            ProjectMember.Create(projectB.Id, memberB.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ChangeProjectMemberRoleHandler(Factory(projectA), _authorization);
        var denied = await handler.HandleAsync(
            new ChangeProjectMemberRoleCommand(
                new ChangeProjectMemberRoleRequest(projectB.Id, memberB.Id, MemberRole.Admin),
                Human(ownerA.Id, projectA.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);
        Assert.Equal(MemberRole.Member, await _db.ProjectMembers
            .AsNoTracking()
            .Where(item => item.ProjectId == projectB.Id && item.UserId == memberB.Id)
            .Select(item => item.Role)
            .SingleAsync(TestContext.Current.CancellationToken));
    }
}
