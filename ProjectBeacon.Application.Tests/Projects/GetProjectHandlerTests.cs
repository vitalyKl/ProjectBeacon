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
using Microsoft.EntityFrameworkCore;

public sealed class GetProjectHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public GetProjectHandlerTests()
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
    public async Task ProjectMember_CannotReadSiblingProjectThroughOrganizationTenantScope()
    {
        var org = Org.Create("Shared organization");
        var ownProject = Project.Create("Own project", null, org.Id);
        var siblingProject = Project.Create("Sibling project", null, org.Id);
        var member = User.Create("project-member", "project-member@example.test", "hash");

        _db.Orgs.Add(org);
        _db.Projects.AddRange(ownProject, siblingProject);
        _db.Users.Add(member);
        _db.ProjectMembers.Add(ProjectMember.Create(ownProject.Id, member.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Project rows are EF/RLS-filtered by OrgId, so this scope can physically
        // resolve both projects. Authorization must still enforce exact membership.
        var tenant = new TenantContext();
        tenant.Assign(null, org.Id, unscoped: false);
        var handler = new GetProjectHandler(
            HandlerSqlite.Factory(_connection, tenant),
            new AuthorizationService());
        var actor = new ActorContext(
            ActorType.Human, member.Id, false, null, null, null, org.Id, ApiTokenCapability.None);

        var own = await handler.HandleAsync(
            new GetProjectCommand(new GetProjectRequest(ownProject.Id), actor),
            TestContext.Current.CancellationToken);
        var sibling = await handler.HandleAsync(
            new GetProjectCommand(new GetProjectRequest(siblingProject.Id), actor),
            TestContext.Current.CancellationToken);

        Assert.True(own.Success, own.Error);
        Assert.Equal(ownProject.Id, own.Value!.Id);
        Assert.False(sibling.Success);
        Assert.Equal(ErrorKind.Forbidden, sibling.Kind);
    }

    [Fact]
    public async Task OrganizationAdmin_CanReadProjectMetadataWithoutDirectProjectMembership()
    {
        var org = Org.Create("Managed organization");
        var project = Project.Create("Managed project", null, org.Id);
        var admin = User.Create("organization-admin", "organization-admin@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(admin);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tenant = new TenantContext();
        tenant.Assign(null, org.Id, unscoped: false);
        var handler = new GetProjectHandler(
            HandlerSqlite.Factory(_connection, tenant),
            new AuthorizationService());
        var actor = new ActorContext(
            ActorType.Human, admin.Id, false, null, null, null, org.Id, ApiTokenCapability.None);

        var result = await handler.HandleAsync(
            new GetProjectCommand(new GetProjectRequest(project.Id), actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(project.Id, result.Value!.Id);
    }
}
