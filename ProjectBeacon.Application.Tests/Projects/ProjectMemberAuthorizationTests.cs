namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Projects;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;

public sealed class ProjectMemberAuthorizationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public ProjectMemberAuthorizationTests()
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
    public async Task GetProjectMembers_DeniesOrdinaryMembersAndAllowsProjectOwners()
    {
        var org = Org.Create("Project member access organization");
        var project = Project.Create("Project", null, org.Id);
        var owner = User.Create("project-owner", "project-owner@example.test", "hash");
        var member = User.Create("project-member", "project-member@example.test", "hash");
        var other = User.Create("other-member", "other-member@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.AddRange(owner, member, other);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
            ProjectMember.Create(project.Id, member.Id, MemberRole.Member),
            ProjectMember.Create(project.Id, other.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tenant = new TenantContext();
        tenant.Assign(project.Id, org.Id, unscoped: false);
        var handler = new GetProjectMembersHandler(
            HandlerSqlite.Factory(_connection, tenant),
            new AuthorizationService());

        var denied = await handler.HandleAsync(
            new GetProjectMembersCommand(
                new GetProjectMembersRequest(project.Id),
                Human(member.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);

        var allowed = await handler.HandleAsync(
            new GetProjectMembersCommand(
                new GetProjectMembersRequest(project.Id),
                Human(owner.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal(3, allowed.Value!.Count);
        Assert.Contains(allowed.Value, item => item.Email == member.Email);
        Assert.Contains(allowed.Value, item => item.Email == other.Email);
    }

    [Theory]
    [InlineData(MemberRole.Member)]
    [InlineData(MemberRole.Admin)]
    public async Task OrganizationOwnerCanGrantProjectOwnerDespiteLowerDirectProjectRole(MemberRole directRole)
    {
        var org = Org.Create("Inherited ownership organization");
        var project = Project.Create("Managed project", null, org.Id);
        var orgOwner = User.Create("org-owner", "org-owner@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(orgOwner);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, orgOwner.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, orgOwner.Id, directRole));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var grant = await new AuthorizationService().CanAddMemberAsync(
            _db, Human(orgOwner.Id), project.Id, MemberRole.Owner,
            TestContext.Current.CancellationToken);

        Assert.True(grant.Success, grant.Error);
    }

    private static ActorContext Human(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
}
