namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Identity;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;

public sealed class CurrentProjectLookupTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public CurrentProjectLookupTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Theory]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    public async Task OrganizationOwnerOrAdminWithoutProjectsGetsOrganizationOnlyScope(MemberRole role)
    {
        var org = Org.Create("Organization without projects");
        var user = User.Create("organization-manager", "organization-manager@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(user);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, role));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            _db, user.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.Null(projectId);
        Assert.Equal(org.Id, orgId);
    }

    [Fact]
    public async Task OrganizationMemberWithoutProjectDoesNotReceiveOrganizationTenantScope()
    {
        var org = Org.Create("Organization member without project");
        var user = User.Create("organization-member", "organization-member@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(user);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            _db, user.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.Null(projectId);
        Assert.Null(orgId);
    }

    [Fact]
    public async Task OrganizationMemberWithProjectMembershipGetsItsProjectAndOrganizationScope()
    {
        var org = Org.Create("Organization member project scope");
        var project = Project.Create("Member project", null, org.Id);
        var user = User.Create("organization-project-member", "organization-project-member@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(user);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            _db, user.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(project.Id, projectId);
        Assert.Equal(org.Id, orgId);
    }

    [Theory]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    [InlineData(MemberRole.Member)]
    public async Task SuspendedOrganizationDoesNotResolveProjectOrOrganizationScope(MemberRole role)
    {
        var org = Org.Create("Suspended organization");
        var project = Project.Create("Suspended project", null, org.Id);
        var user = User.Create("suspended-member-" + role, $"suspended-{role}@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(user);
        if (role == MemberRole.Member)
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
        else
            _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, role));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            _db, user.Id, isAdmin: false, preferredProjectId: project.Id,
            ct: TestContext.Current.CancellationToken);

        Assert.Null(projectId);
        Assert.Null(orgId);
    }

    [Fact]
    public async Task PreferredSuspendedProjectFallsBackToAnotherActiveProject()
    {
        var suspendedOrg = Org.Create("Suspended preferred organization");
        var activeOrg = Org.Create("Active fallback organization");
        var suspendedProject = Project.Create("Suspended preferred project", null, suspendedOrg.Id);
        var activeProject = Project.Create("Active fallback project", null, activeOrg.Id);
        var user = User.Create("multi-org-member", "multi-org-member@example.test", "hash");
        _db.Orgs.AddRange(suspendedOrg, activeOrg);
        _db.Projects.AddRange(suspendedProject, activeProject);
        _db.Users.Add(user);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(suspendedProject.Id, user.Id, MemberRole.Member),
            ProjectMember.Create(activeProject.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        suspendedOrg.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            _db, user.Id, isAdmin: false, preferredProjectId: suspendedProject.Id,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(activeProject.Id, projectId);
        Assert.Equal(activeOrg.Id, orgId);
    }

    [Fact]
    public async Task SystemAdminDoesNotResolveProjectsFromSuspendedOrganizations()
    {
        var org = Org.Create("Suspended administrator organization");
        var project = Project.Create("Suspended administrator project", null, org.Id);
        var admin = User.Create("suspended-org-admin", "suspended-org-admin@example.test", "hash", isAdmin: true);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(admin);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var withoutPreference = await CurrentProjectLookup.ForUserAsync(
            _db, admin.Id, isAdmin: true, ct: TestContext.Current.CancellationToken);
        var withPreference = await CurrentProjectLookup.ForUserAsync(
            _db, admin.Id, isAdmin: true, preferredProjectId: project.Id,
            ct: TestContext.Current.CancellationToken);

        Assert.Null(withoutPreference.ProjectId);
        Assert.Null(withoutPreference.OrgId);
        Assert.Null(withPreference.ProjectId);
        Assert.Null(withPreference.OrgId);
    }

    [Fact]
    public async Task OrganizationMemberPreferredOrganizationCannotResolveAnotherOrganization()
    {
        var memberOrg = Org.Create("Member organization");
        var otherOrg = Org.Create("Other organization");
        var user = User.Create("org-member-scoped", "org-member-scoped@example.test", "hash");
        _db.Orgs.AddRange(memberOrg, otherOrg);
        _db.Users.Add(user);
        _db.OrgMembers.Add(OrgMember.Create(memberOrg.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (projectId, orgId) = await CurrentProjectLookup.ForUserAsync(
            _db, user.Id, isAdmin: false, ct: TestContext.Current.CancellationToken,
            preferredOrgId: otherOrg.Id);

        Assert.Null(projectId);
        Assert.Null(orgId);
    }

    [Fact]
    public async Task OrganizationOnlyScopeDoesNotGrantProjectReadToOrganizationMember()
    {
        var org = Org.Create("Organization-only access");
        var project = Project.Create("Private project", null, org.Id);
        var user = User.Create("org-member-project-denied", "org-member-project-denied@example.test", "hash");
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.Users.Add(user);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.Human, user.Id, false, null, null, null, org.Id, ApiTokenCapability.None);
        var permission = await new AuthorizationService().CanAsync(
            _db, actor, ResourceType.Project, AuthAction.Read,
            projectId: project.Id, orgId: org.Id, ct: TestContext.Current.CancellationToken);

        Assert.False(permission.Success);
        Assert.Equal(ErrorKind.Forbidden, permission.Kind);
    }
}
