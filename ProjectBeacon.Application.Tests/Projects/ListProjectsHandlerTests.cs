namespace ProjectBeacon.Application.Tests.Projects;

using Application.Authorization;
using Application.Projects;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Tests;

public sealed class ListProjectsHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public ListProjectsHandlerTests()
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
    public async Task ListProjects_ExcludesSuspendedOrganizationsForAdminAndMembers()
    {
        var activeOrg = Org.Create("Active organization");
        var suspendedOrg = Org.Create("Suspended organization");
        var activeProject = Project.Create("Active project", null, activeOrg.Id);
        var suspendedMemberProject = Project.Create("Suspended member project", null, suspendedOrg.Id);
        var suspendedManagedProject = Project.Create("Suspended managed project", null, suspendedOrg.Id);
        var systemAdmin = User.Create("list-projects-admin", "list-projects-admin@example.test", "hash", isAdmin: true);
        var member = User.Create("list-projects-member", "list-projects-member@example.test", "hash");
        var orgAdmin = User.Create("list-projects-org-admin", "list-projects-org-admin@example.test", "hash");

        _db.Orgs.AddRange(activeOrg, suspendedOrg);
        _db.Projects.AddRange(activeProject, suspendedMemberProject, suspendedManagedProject);
        _db.Users.AddRange(systemAdmin, member, orgAdmin);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(activeProject.Id, member.Id, MemberRole.Member),
            ProjectMember.Create(suspendedMemberProject.Id, member.Id, MemberRole.Member));
        _db.OrgMembers.AddRange(
            OrgMember.Create(activeOrg.Id, orgAdmin.Id, MemberRole.Admin),
            OrgMember.Create(suspendedOrg.Id, orgAdmin.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        suspendedOrg.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListProjectsHandler(HandlerSqlite.Factory(_connection));
        var systemAdminActor = new ActorContext(
            ActorType.Human, systemAdmin.Id, true, null, null, null, null, ApiTokenCapability.None);
        var memberActor = new ActorContext(
            ActorType.Human, member.Id, false, null, null, null, null, ApiTokenCapability.None);
        var orgAdminActor = new ActorContext(
            ActorType.Human, orgAdmin.Id, false, null, null, null, null, ApiTokenCapability.None);

        var adminList = await handler.HandleAsync(
            new ListProjectsCommand(new ListProjectsRequest(null), systemAdminActor),
            TestContext.Current.CancellationToken);
        var memberList = await handler.HandleAsync(
            new ListProjectsCommand(new ListProjectsRequest(null), memberActor),
            TestContext.Current.CancellationToken);
        var orgAdminList = await handler.HandleAsync(
            new ListProjectsCommand(new ListProjectsRequest(null), orgAdminActor),
            TestContext.Current.CancellationToken);

        Assert.True(adminList.Success, adminList.Error);
        Assert.True(memberList.Success, memberList.Error);
        Assert.True(orgAdminList.Success, orgAdminList.Error);
        Assert.Equal(activeProject.Id, Assert.Single(adminList.Value!).Id);
        Assert.Equal(activeProject.Id, Assert.Single(memberList.Value!).Id);
        Assert.Equal(activeProject.Id, Assert.Single(orgAdminList.Value!).Id);
    }
}
