namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Identity;
using Application.Persistence;
using Application.Projects;
using Domain.Entities.Identity;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class CreateProjectWizardTests : IDisposable
{
    private readonly BeaconDbContext _db;
    private readonly SqliteConnection _connection;
    private readonly IDisposable _unscoped;

    public CreateProjectWizardTests()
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
    public async Task CreateProject_RejectsCreatorBoundApiTokenWhenAuthorizationServiceIsAbsent()
    {
        var owner = User.Create("api-token-owner", "api-token-owner@example.com", "hash");
        var org = Domain.Entities.Identity.Org.Create("Token owner's workspace");
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // A token's UserId is CreatedByUserId metadata. The null-authorization fallback
        // must not reinterpret it as a Human owner and create a project on their behalf.
        var tokenActor = new ActorContext(
            ActorType.ApiToken,
            owner.Id,
            false,
            Guid.NewGuid(),
            null,
            null,
            null,
            ApiTokenCapability.Admin);
        var tenant = new TenantContext();
        var handler = new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            auth: null,
            tenant);

        var result = await handler.HandleAsync(
            new CreateProjectCommand(
                new CreateProjectRequest("Unauthorized project", null, org.Id),
                tokenActor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Equal(
            "A verified Human actor is required to create a project.",
            result.Error);
        Assert.False(await _db.Projects.IgnoreQueryFilters().AnyAsync(
            project => project.OrgId == org.Id,
            TestContext.Current.CancellationToken));
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
            member => member.ProjectId != Guid.Empty && member.UserId == owner.Id,
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(OrganizationLifecycleStatus.Suspended)]
    [InlineData(OrganizationLifecycleStatus.Closed)]
    public async Task CreateProject_RejectsInactiveOrganizationWhenAuthorizationServiceIsAbsent(
        OrganizationLifecycleStatus lifecycleStatus)
    {
        var owner = User.Create(
            "inactive-org-owner-" + lifecycleStatus,
            $"inactive-org-owner-{lifecycleStatus}@example.com",
            "hash");
        var org = Domain.Entities.Identity.Org.Create("Inactive workspace");
        if (lifecycleStatus == OrganizationLifecycleStatus.Closed)
        {
            org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
            org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Closed, DateTime.UtcNow);
        }
        else
        {
            org.ChangeLifecycleStatus(lifecycleStatus, DateTime.UtcNow);
        }

        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CreateProjectHandler(
            HandlerSqlite.Factory(_connection),
            auth: null,
            new TenantContext());
        var result = await handler.HandleAsync(
            new CreateProjectCommand(
                new CreateProjectRequest("Should not be created", null, org.Id),
                new ActorContext(
                    ActorType.Human, owner.Id, false, null, null, null, org.Id,
                    ApiTokenCapability.None)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.False(await _db.Projects.IgnoreQueryFilters().AnyAsync(
            project => project.OrgId == org.Id,
            TestContext.Current.CancellationToken));
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
            member => member.ProjectId != Guid.Empty && member.UserId == owner.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Wizard_CreatesOrgProjectAndStarterLabels()
    {
        var user = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var tenant = new TenantContext();
        var org = await HandlerSqlite.CreateOrgHandler(HandlerSqlite.Factory(_connection), tenant).HandleAsync(new CreateOrgCommand(new CreateOrgRequest("Acme", null), actor), TestContext.Current.CancellationToken);
        Assert.True(org.Success, org.Error);

        var project = await new CreateProjectHandler(HandlerSqlite.Factory(_connection), auth: new AuthorizationService(), tenant).HandleAsync(new CreateProjectCommand(
            new CreateProjectRequest("Beacon", "desc", org.Value!.Id), actor), TestContext.Current.CancellationToken);
        Assert.True(project.Success, project.Error);
        Assert.Equal(org.Value.Id, project.Value!.OrgId);

        var labels = await new ListLabelsHandler(HandlerSqlite.Factory(_connection)).HandleAsync(new ListLabelsRequest(project.Value.Id), TestContext.Current.CancellationToken);
        Assert.True(labels.Success);
        Assert.Equal(5, labels.Value!.Count);
        Assert.Contains(labels.Value, l => l.Name == "API" && l.PathPrefix == "ProjectBeacon.API");
        Assert.Contains(labels.Value, l => l.Name == "Web");
        Assert.Contains(labels.Value, l => l.Name == "CLI");
    }

    [Fact]
    public async Task CreateOrg_InviteOnlyPolicy_IsEnforcedOutsideTheApiEndpoint()
    {
        var user = User.Create("blocked", "blocked@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var tenant = new TenantContext();
        var result = await HandlerSqlite.CreateOrgHandler(
                HandlerSqlite.Factory(_connection),
                tenant,
                environmentName: "Production")
            .HandleAsync(
                new CreateOrgCommand(new CreateOrgRequest("Blocked Org", null), actor),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Contains("provisioned by the ProjectBeacon platform operator", result.Error);
        Assert.False(await _db.Orgs.IgnoreQueryFilters().AnyAsync(
            org => org.Name == "Blocked Org",
            TestContext.Current.CancellationToken));
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            member => member.UserId == user.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_UsesSeparateTenantInstances_ScopedTenantUntouched()
    {
        var user = User.Create("dave", "dave@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var scoped = new TenantContext();
        var factory = new CapturingFactory(HandlerSqlite.Factory(_connection));

        var org = await HandlerSqlite.CreateOrgHandler(factory, scoped).HandleAsync(new CreateOrgCommand(new CreateOrgRequest("Acme", null), actor), TestContext.Current.CancellationToken);
        Assert.True(org.Success, org.Error);
        var project = await new CreateProjectHandler(factory, auth: new AuthorizationService(), scoped).HandleAsync(new CreateProjectCommand(new CreateProjectRequest("Beacon", null, org.Value!.Id), actor), TestContext.Current.CancellationToken);
        Assert.True(project.Success, project.Error);

        // Every tenant-keyed context ran on a separate instance, never the circuit's
        // scoped tenant — concurrent operations on the same circuit keep their own tenant.
        Assert.NotEmpty(factory.WindowTenants);
        Assert.All(factory.WindowTenants, t => Assert.NotSame(t, scoped));
        Assert.Null(scoped.ProjectId);
        Assert.Null(scoped.OrgId);
        Assert.False(scoped.Unscoped);
    }

    [Fact]
    public async Task ListAdministrableOrgs_ReturnsOnlyActiveOwnerAndAdminOrganizations()
    {
        var user = User.Create("multi-org-admin", "multi-org-admin@example.com", "hash");
        var other = User.Create("other-owner", "other-owner@example.com", "hash");
        var ownerOrg = Domain.Entities.Identity.Org.Create("Owner workspace");
        var adminOrg = Domain.Entities.Identity.Org.Create("Admin workspace");
        var memberOrg = Domain.Entities.Identity.Org.Create("Member only workspace");
        var otherOrg = Domain.Entities.Identity.Org.Create("Other user's workspace");
        var suspendedOrg = Domain.Entities.Identity.Org.Create("Suspended workspace");
        suspendedOrg.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);

        _db.Users.AddRange(user, other);
        _db.Orgs.AddRange(ownerOrg, adminOrg, memberOrg, otherOrg, suspendedOrg);
        _db.OrgMembers.AddRange(
            OrgMember.Create(ownerOrg.Id, user.Id, MemberRole.Owner),
            OrgMember.Create(adminOrg.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(memberOrg.Id, user.Id, MemberRole.Member),
            OrgMember.Create(otherOrg.Id, other.Id, MemberRole.Owner),
            OrgMember.Create(suspendedOrg.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var handler = new ListAdministrableOrgsHandler(HandlerSqlite.Factory(_connection));

        var result = await handler.HandleAsync(
            new ListAdministrableOrgsCommand(actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(
            new[] { "Admin workspace", "Owner workspace" },
            result.Value!.Select(org => org.Name).ToArray());
        Assert.DoesNotContain(result.Value!, org => org.Id == memberOrg.Id);
        Assert.DoesNotContain(result.Value!, org => org.Id == otherOrg.Id);
        Assert.DoesNotContain(result.Value!, org => org.Id == suspendedOrg.Id);
    }

    [Fact]
    public async Task ListAdministrableOrgs_RejectsNonHumanActor()
    {
        var handler = new ListAdministrableOrgsHandler(HandlerSqlite.Factory(_connection));
        var result = await handler.HandleAsync(
            new ListAdministrableOrgsCommand(ActorContext.Anonymous),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
    }

    [Fact]
    public async Task CreateProject_CanTargetAnotherOrganizationWhereActorIsOwner()
    {
        var user = User.Create("multi-org-owner", "multi-org-owner@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(
            ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var tenant = new TenantContext();
        var factory = HandlerSqlite.Factory(_connection);
        var createOrg = HandlerSqlite.CreateOrgHandler(factory, tenant);

        var firstOrg = await createOrg.HandleAsync(
            new CreateOrgCommand(new CreateOrgRequest("First workspace", null), actor),
            TestContext.Current.CancellationToken);
        var targetOrg = await createOrg.HandleAsync(
            new CreateOrgCommand(new CreateOrgRequest("Second workspace", null), actor),
            TestContext.Current.CancellationToken);
        Assert.True(firstOrg.Success, firstOrg.Error);
        Assert.True(targetOrg.Success, targetOrg.Error);

        // Simulate a Blazor circuit whose active organization differs from the selected target.
        tenant.Assign(null, firstOrg.Value!.Id, unscoped: false);

        var result = await new CreateProjectHandler(
                factory, auth: new AuthorizationService(), tenant)
            .HandleAsync(
                new CreateProjectCommand(
                    new CreateProjectRequest("Second workspace project", null, targetOrg.Value!.Id),
                    actor),
                TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(targetOrg.Value.Id, result.Value!.OrgId);
        Assert.Null(tenant.ProjectId);
        Assert.Equal(firstOrg.Value.Id, tenant.OrgId);
        Assert.False(tenant.Unscoped);
    }

    private sealed class CapturingFactory : IBeaconDbFactory
    {
        private readonly IBeaconDbFactory _inner;
        public List<ITenantContext> WindowTenants { get; } = new();

        public CapturingFactory(IBeaconDbFactory inner) => _inner = inner;

        public IBeaconDb CreateDbContext() => _inner.CreateDbContext();

        public IBeaconDb CreateDbContext(ITenantContext tenant)
        {
            WindowTenants.Add(tenant);
            return _inner.CreateDbContext(tenant);
        }
    }

    [Fact]
    public async Task CreateProject_ForeignOrg_Forbidden_WithDescriptiveMessage()
    {
        var owner = User.Create("owner", "owner@example.com", "hash");
        var outsider = User.Create("outsider", "outsider@example.com", "hash");
        _db.Users.Add(owner);
        _db.Users.Add(outsider);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var ownerActor = new ActorContext(ActorType.Human, owner.Id, false, null, null, null, null, ApiTokenCapability.None);
        var tenant = new TenantContext();
        var org = await HandlerSqlite.CreateOrgHandler(HandlerSqlite.Factory(_connection), tenant).HandleAsync(new CreateOrgCommand(new CreateOrgRequest("Acme", null), ownerActor), TestContext.Current.CancellationToken);
        Assert.True(org.Success, org.Error);

        var outsiderActor = new ActorContext(ActorType.Human, outsider.Id, false, null, null, null, null, ApiTokenCapability.None);
        var result = await new CreateProjectHandler(HandlerSqlite.Factory(_connection), auth: new AuthorizationService(), tenant).HandleAsync(new CreateProjectCommand(
            new CreateProjectRequest("Intruder", null, org.Value!.Id), outsiderActor), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Equal("You need Owner or Admin rights in this org to create a project.", result.Error);
        Assert.Null(tenant.ProjectId);
    }

    [Fact]
    public async Task Wizard_AddsCreatorAsOwner_AndCurrentProjectIgnoresStaleTenantScope()
    {
        var user = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = new ActorContext(ActorType.Human, user.Id, false, null, null, null, null, ApiTokenCapability.None);
        var tenant = new TenantContext();
        var org = await HandlerSqlite.CreateOrgHandler(HandlerSqlite.Factory(_connection), tenant).HandleAsync(
            new CreateOrgCommand(new CreateOrgRequest("Acme", null), actor), TestContext.Current.CancellationToken);
        Assert.True(org.Success, org.Error);

        var project = await new CreateProjectHandler(HandlerSqlite.Factory(_connection), auth: new AuthorizationService(), tenant).HandleAsync(new CreateProjectCommand(
            new CreateProjectRequest("Beacon", "desc", org.Value!.Id), actor), TestContext.Current.CancellationToken);
        Assert.True(project.Success, project.Error);

        var orgMember = await _db.OrgMembers.SingleAsync(m => m.OrgId == org.Value.Id, TestContext.Current.CancellationToken);
        Assert.Equal(user.Id, orgMember.UserId);
        Assert.Equal(MemberRole.Owner, orgMember.Role);

        var projectMember = await _db.ProjectMembers.SingleAsync(m => m.ProjectId == project.Value!.Id, TestContext.Current.CancellationToken);
        Assert.Equal(user.Id, projectMember.UserId);
        Assert.Equal(MemberRole.Owner, projectMember.Role);

        using (TenantScope.EnterProjectScope(Guid.Empty))
        using (TenantScope.EnterOrgScope(Guid.Empty))
        {
            var missed = await new GetCurrentProjectHandler(HandlerSqlite.Factory(_connection)).HandleAsync(TestContext.Current.CancellationToken);
            Assert.Null(missed.Value);

            var current = await new GetCurrentProjectHandler(HandlerSqlite.Factory(_connection)).HandleAsync(user.Id, isAdmin: false, ct: TestContext.Current.CancellationToken);
            Assert.True(current.Success);
            Assert.NotNull(current.Value);
            Assert.Equal(project.Value!.Id, current.Value!.Id);
        }
    }
}
