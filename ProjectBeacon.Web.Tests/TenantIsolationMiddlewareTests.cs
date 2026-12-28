namespace ProjectBeacon.Web.Tests;

using System.Security.Claims;
using Application.Authorization;
using Application.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class TenantIsolationMiddlewareTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;

    public TenantIsolationMiddlewareTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = new BeaconDbContext(new DbContextOptionsBuilder<BeaconDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static void SetCreatedAt(Project project, DateTime when)
        => typeof(Project).GetProperty(nameof(Project.CreatedAt))!.SetValue(project, when);

    private static void SetJoinedAt(ProjectMember member, DateTime when)
        => typeof(ProjectMember).GetProperty(nameof(ProjectMember.JoinedAt))!.SetValue(member, when);

    private static ClaimsPrincipal DevicePrincipal(Guid deviceId, Guid ownerId)
        => new(new ClaimsIdentity(
            [
                new Claim("device_id", deviceId.ToString()),
                new Claim("device_owner_id", ownerId.ToString())
            ], ActorContextFactory.DeviceTokenAuthType));

    [Fact]
    public async Task FormerProjectMember_DeviceOwnerGetsOnlyExactRuntimeDetachScope()
    {
        var org = Org.Create("Former member runtime cleanup");
        var project = Project.Create("Former member project", null, org.Id);
        var user = User.Create("former-runtime-owner", "former-runtime-owner@example.com", "hash");
        var device = DaemonDevice.Create(
            "former-owner-device",
            user.Id,
            "fingerprint-" + Guid.NewGuid().ToString("N"),
            "token-hash-" + Guid.NewGuid().ToString("N"),
            "token-prefix");
        var runtime = ProjectRuntime.Create(project.Id, device.Id, "/workspace/former-member");
        var membership = ProjectMember.Create(project.Id, user.Id, MemberRole.Member);

        _db.Orgs.Add(org);
        _db.Users.Add(user);
        _db.Projects.Add(project);
        _db.DaemonDevices.Add(device);
        _db.ProjectRuntimes.Add(runtime);
        _db.ProjectMembers.Add(membership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        _db.ProjectMembers.Remove(membership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tenant = new TenantContext();
        Guid? scopedProject = null;
        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scopedProject = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        using var provider = new ServiceCollection()
            .AddScoped<ITenantContext>(_ => tenant)
            .BuildServiceProvider();

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false")
            ], "Cookies")),
            RequestServices = provider
        };
        http.Request.Method = HttpMethods.Delete;
        http.Request.RouteValues["projectId"] = project.Id.ToString();
        http.Request.RouteValues["id"] = runtime.Id.ToString();
        http.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/v1/projects/{projectId:guid}/runtimes/{id:guid}"),
            0,
            new EndpointMetadataCollection(),
            "DetachRuntime"));

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(project.Id, scopedProject);
        Assert.Equal(org.Id, scopedOrg);
        Assert.Equal(project.Id, tenant.ProjectId);
        Assert.Equal(org.Id, tenant.OrgId);

        // The exception is method-and-endpoint specific: a GET to the same template
        // does not regain visibility or allow the former member to browse project data.
        var getTenant = new TenantContext();
        Guid? getProject = null;
        var getMiddleware = new TenantIsolationMiddleware(_ =>
        {
            getProject = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        using var getProvider = new ServiceCollection()
            .AddScoped<ITenantContext>(_ => getTenant)
            .BuildServiceProvider();
        var get = new DefaultHttpContext
        {
            User = http.User,
            RequestServices = getProvider
        };
        get.Request.Method = HttpMethods.Get;
        get.Request.RouteValues["projectId"] = project.Id.ToString();
        get.Request.RouteValues["id"] = runtime.Id.ToString();
        get.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/v1/projects/{projectId:guid}/runtimes/{id:guid}"),
            0,
            new EndpointMetadataCollection(),
            "DetachRuntime"));

        await getMiddleware.InvokeAsync(get, _db);

        Assert.Equal(Guid.Empty, getProject);
        Assert.Equal(Guid.Empty, getTenant.ProjectId);
        Assert.Equal(Guid.Empty, getTenant.OrgId);
    }

    [Fact]
    public async Task OrganizationOwnerWithoutProjectMembership_ScopesToOrganizationOnly()
    {
        var org = Org.Create("Org-only tenant");
        var user = User.Create("org-only-http", "org-only-http@example.com", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tenant = new TenantContext();
        Guid? scopedProject = Guid.Empty;
        Guid? scopedOrg = Guid.Empty;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scopedProject = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext>(_ => tenant);
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false")
            ], "Cookies")),
            RequestServices = provider
        };

        await middleware.InvokeAsync(http, _db);

        Assert.Null(scopedProject);
        Assert.Equal(org.Id, scopedOrg);
        Assert.Null(tenant.ProjectId);
        Assert.Equal(org.Id, tenant.OrgId);
        Assert.True(tenant.LifecycleEnforced);
        Assert.Equal(OrganizationLifecycleStatus.Active, tenant.LifecycleStatus);
    }

    [Fact]
    public async Task OrganizationMemberWithoutProjectMembership_RemainsFailClosed()
    {
        var org = Org.Create("Org member without project");
        var user = User.Create("org-member-http", "org-member-http@example.com", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tenant = new TenantContext();
        Guid? scopedProject = null;
        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scopedProject = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var services = new ServiceCollection();
        services.AddScoped<ITenantContext>(_ => tenant);
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false")
            ], "Cookies")),
            RequestServices = provider
        };

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(Guid.Empty, scopedProject);
        Assert.Equal(Guid.Empty, scopedOrg);
        Assert.Equal(Guid.Empty, tenant.ProjectId);
        Assert.Equal(Guid.Empty, tenant.OrgId);
        Assert.False(tenant.LifecycleEnforced);
    }

    [Fact]
    public async Task OrganizationHeader_CannotSelectOrganizationWithoutMembership()
    {
        var ownedOrg = Org.Create("Owned org");
        var foreignOrg = Org.Create("Foreign org");
        var user = User.Create("org-header-http", "org-header-http@example.com", "hash");
        _db.Orgs.AddRange(ownedOrg, foreignOrg);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(ownedOrg.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false")
            ], "Cookies"))
        };
        http.Request.Headers["X-Org-Id"] = foreignOrg.Id.ToString();

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(Guid.Empty, scopedOrg);
    }

    [Fact]
    public async Task OwnedOrganizationHeader_CannotDowngradeForeignProjectRequestToOrgScope()
    {
        var ownedOrg = Org.Create("Owned org with a foreign project request");
        var foreignOrg = Org.Create("Foreign project organization");
        var foreignProject = Project.Create("Foreign project", null, foreignOrg.Id);
        var user = User.Create("org-project-header", "org-project-header@example.com", "hash");
        _db.Orgs.AddRange(ownedOrg, foreignOrg);
        _db.Users.Add(user);
        _db.Projects.Add(foreignProject);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(ownedOrg.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scopedProject = null;
        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scopedProject = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false")
            ], "Cookies"))
        };
        http.Request.Headers["X-Org-Id"] = ownedOrg.Id.ToString();
        http.Request.Headers["X-Project-Id"] = foreignProject.Id.ToString();

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(Guid.Empty, scopedProject);
        Assert.Equal(Guid.Empty, scopedOrg);
    }

    [Fact]
    public async Task ApiToken_CannotOverrideBoundProjectOrganization()
    {
        var boundOrg = Org.Create("API token bound organization");
        var foreignOrg = Org.Create("API token foreign organization");
        var boundProject = Project.Create("API token project", null, boundOrg.Id);
        _db.Orgs.AddRange(boundOrg, foreignOrg);
        _db.Projects.Add(boundProject);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scopedProject = null;
        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scopedProject = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("project_id", boundProject.Id.ToString()),
                new Claim("token_id", Guid.NewGuid().ToString())
            ], ActorContextFactory.ApiTokenAuthType))
        };
        http.Request.Headers["X-Org-Id"] = foreignOrg.Id.ToString();

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(Guid.Empty, scopedProject);
        Assert.Equal(Guid.Empty, scopedOrg);
    }

    [Fact]
    public async Task DeviceToken_WithProjectHeader_ScopesToHeaderProject()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var oldest = Project.Create("A", null, org.Id);
        var other = Project.Create("B", null, org.Id);
        _db.Projects.AddRange(oldest, other);
        var user = User.Create("owner", "owner@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var memberOldest = ProjectMember.Create(oldest.Id, user.Id, MemberRole.Owner);
        SetJoinedAt(memberOldest, DateTime.UtcNow.AddDays(-1));
        _db.ProjectMembers.AddRange(memberOldest, ProjectMember.Create(other.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var device = Guid.NewGuid();
        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext { User = DevicePrincipal(device, user.Id) };
        http.Request.Headers["X-Project-Id"] = other.Id.ToString();

        await mw.InvokeAsync(http, _db);
        Assert.Equal(other.Id, scoped);
    }

    [Fact]
    public async Task DeviceToken_WithoutProjectHeader_ScopesToOldestMembership()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var oldest = Project.Create("A", null, org.Id);
        var other = Project.Create("B", null, org.Id);
        _db.Projects.AddRange(oldest, other);
        var user = User.Create("owner2", "owner2@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var memberOldest = ProjectMember.Create(oldest.Id, user.Id, MemberRole.Owner);
        SetJoinedAt(memberOldest, DateTime.UtcNow.AddDays(-1));
        _db.ProjectMembers.AddRange(memberOldest, ProjectMember.Create(other.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var device = Guid.NewGuid();
        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext { User = DevicePrincipal(device, user.Id) };

        await mw.InvokeAsync(http, _db);
        Assert.Equal(oldest.Id, scoped);
    }


    [Fact]
    public async Task DeviceToken_WithoutProjectHeader_PrefersActiveMembershipToOlderSuspendedTenant()
    {
        var suspendedOrg = Org.Create("Old suspended org");
        suspendedOrg.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        var activeOrg = Org.Create("New active org");
        _db.Orgs.AddRange(suspendedOrg, activeOrg);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var oldProject = Project.Create("Suspended A", null, suspendedOrg.Id);
        var activeProject = Project.Create("Active B", null, activeOrg.Id);
        _db.Projects.AddRange(oldProject, activeProject);
        var user = User.Create("multi-org-device", "multi-org-device@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var oldMembership = ProjectMember.Create(oldProject.Id, user.Id, MemberRole.Owner);
        SetJoinedAt(oldMembership, DateTime.UtcNow.AddDays(-10));
        var activeMembership = ProjectMember.Create(activeProject.Id, user.Id, MemberRole.Member);
        SetJoinedAt(activeMembership, DateTime.UtcNow.AddDays(-1));
        _db.ProjectMembers.AddRange(oldMembership, activeMembership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        OrganizationLifecycleStatus? lifecycle = null;
        var tenant = new TenantContext();
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = tenant.ProjectId ?? TenantScope.CurrentProjectId;
            lifecycle = tenant.LifecycleStatus;
            return Task.CompletedTask;
        });
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddScoped<ITenantContext>(_ => tenant);
        var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            User = DevicePrincipal(Guid.NewGuid(), user.Id),
            RequestServices = provider
        };

        await middleware.InvokeAsync(http, _db);
        Assert.Equal(activeProject.Id, scoped);
        Assert.Equal(OrganizationLifecycleStatus.Active, lifecycle);
        provider.Dispose();
    }

    [Fact]
    public async Task StaleCookieProjectId_ReplacedByMembership()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var stale = Project.Create("A", null, org.Id);
        var live = Project.Create("B", null, org.Id);
        _db.Projects.AddRange(stale, live);
        var user = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ProjectMembers.Add(ProjectMember.Create(live.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false"),
                new Claim("project_id", stale.Id.ToString())
            ], "Cookies"))
        };

        await mw.InvokeAsync(http, _db);
        Assert.Equal(live.Id, scoped);
    }

    [Fact]
    public async Task ValidClaimProjectId_HonoredOverOldestMembership()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var first = Project.Create("A", null, org.Id);
        var second = Project.Create("B", null, org.Id);
        _db.Projects.AddRange(first, second);
        var user = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ProjectMembers.Add(ProjectMember.Create(first.Id, user.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(second.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false"),
                new Claim("project_id", second.Id.ToString())
            ], "Cookies"))
        };

        await mw.InvokeAsync(http, _db);
        Assert.Equal(second.Id, scoped);
    }

    [Fact]
    public async Task AdminClaimProjectId_HonoredWhenProjectExists()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var project = Project.Create("A", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("admin", "admin@example.com", "hash", true);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "true"),
                new Claim("project_id", project.Id.ToString())
            ], "Cookies"))
        };

        await mw.InvokeAsync(http, _db);
        Assert.Equal(project.Id, scoped);
    }

    [Fact]
    public async Task AdminStaleClaim_FallsBackToOldestProject()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var oldest = Project.Create("A", null, org.Id);
        var newer = Project.Create("B", null, org.Id);
        SetCreatedAt(oldest, DateTime.UtcNow.AddDays(-1));
        SetCreatedAt(newer, DateTime.UtcNow);
        _db.Projects.AddRange(oldest, newer);
        var user = User.Create("admin", "admin@example.com", "hash", true);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "true"),
                new Claim("project_id", Guid.NewGuid().ToString())
            ], "Cookies"))
        };

        await mw.InvokeAsync(http, _db);
        Assert.Equal(oldest.Id, scoped);
    }

    [Fact]
    public async Task RemovedFromLastProject_IgnoresStaleCookie()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var project = Project.Create("A", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString())
            ], "Cookies"))
        };

        await mw.InvokeAsync(http, _db);
        Assert.Equal(Guid.Empty, scoped);
    }

    [Theory]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    public async Task OrganizationOwnerOrAdmin_CanEnterProjectTenantWithoutDirectMembership(MemberRole role)
    {
        var org = Org.Create("Inherited access org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create("Inherited access project", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("org-manager-" + role, $"org-manager-{role}@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, role));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false")
            ], "Cookies"))
        };
        http.Request.RouteValues["projectId"] = project.Id.ToString("D");

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(project.Id, scoped);
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(member => member.ProjectId == project.Id && member.UserId == user.Id,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OrganizationMemberWithoutProjectMembership_CannotEnterProjectTenant()
    {
        var org = Org.Create("Org member isolation", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create("Org member project", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("org-member-only", "org-member-only@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false")
            ], "Cookies"))
        };
        http.Request.RouteValues["projectId"] = project.Id.ToString("D");

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(Guid.Empty, scoped);
    }

    [Fact]
    public async Task OrganizationAdminProjectClaim_IsHonoredWithoutDirectProjectMembership()
    {
        var org = Org.Create("Org claim scope", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var project = Project.Create("Org claim project", null, org.Id);
        _db.Projects.Add(project);
        var user = User.Create("org-claim-admin", "org-claim-admin@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D"))
            ], "Cookies"))
        };

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(project.Id, scoped);
    }

    [Fact]
    public async Task OrganizationClaim_PrefersManagedProjectOverMembershipInAnotherOrganization()
    {
        var otherOrg = Org.Create("Other membership org", null);
        var selectedOrg = Org.Create("Selected org scope", null);
        _db.Orgs.AddRange(otherOrg, selectedOrg);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var otherProject = Project.Create("Other membership project", null, otherOrg.Id);
        var selectedProject = Project.Create("Selected org project", null, selectedOrg.Id);
        _db.Projects.AddRange(otherProject, selectedProject);
        var user = User.Create("multi-org-scope-owner", "multi-org-scope-owner@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ProjectMembers.Add(ProjectMember.Create(otherProject.Id, user.Id, MemberRole.Member));
        _db.OrgMembers.AddRange(
            OrgMember.Create(otherOrg.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(selectedOrg.Id, user.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("org_id", selectedOrg.Id.ToString("D"))
            ], "Cookies"))
        };

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(selectedProject.Id, scoped);
    }

    [Fact]
    public async Task ClaimOrgId_ProjectOnlyMember_ResolvesProjectTenant()
    {
        // The cookie-login lookup issues project_id and org_id claims from a ProjectMember
        // tie alone. The claimed org must not fail-closed the scope for a user without an
        // OrgMember row: membership in a project of the org satisfies the explicit-org
        // validation, matching CurrentProjectLookup and circuit revalidation (chat SSE case).
        var org = Org.Create("Claim org", null);
        var project = Project.Create("Claim project", null, org.Id);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        var user = User.Create("claim-org-member", "claim-org-member@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", org.Id.ToString("D"))
            ], "Cookies"))
        };

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(project.Id, scoped);
        Assert.Equal(org.Id, scopedOrg);
    }

    [Fact]
    public async Task ClaimOrgId_WithoutAnyMembership_FailsClosed()
    {
        // A claimed org alone is never a tie: without OrgMember or ProjectMember in the org
        // the explicit-org validation stays fail-closed (the org claim cannot broaden scope).
        var org = Org.Create("Unclaimed org", null);
        _db.Orgs.Add(org);
        var user = User.Create("no-tie-user", "no-tie-user@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        Guid? scopedOrg = null;
        var middleware = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            scopedOrg = TenantScope.CurrentOrgId;
            return Task.CompletedTask;
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("org_id", org.Id.ToString("D"))
            ], "Cookies"))
        };

        await middleware.InvokeAsync(http, _db);

        Assert.Equal(Guid.Empty, scoped);
        Assert.Equal(Guid.Empty, scopedOrg);
    }

    [Fact]
    public async Task ForeignRouteProjectId_IgnoredForNonMember()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var foreign = Project.Create("A", null, org.Id);
        _db.Projects.Add(foreign);
        var user = User.Create("alice", "alice@example.com", "hash");
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Guid? scoped = null;
        var mw = new TenantIsolationMiddleware(_ =>
        {
            scoped = TenantScope.CurrentProjectId;
            return Task.CompletedTask;
        });

        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "false")
            ], "Cookies"))
        };
        http.Request.RouteValues["projectId"] = foreign.Id.ToString();

        await mw.InvokeAsync(http, _db);
        Assert.Equal(Guid.Empty, scoped);
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    public void FromRoute_ReturnsParsedId_ForValidRouteValue(string value)
    {
        var http = new DefaultHttpContext();
        http.Request.RouteValues["projectId"] = value;

        Assert.Equal(Guid.Parse(value), TenantIsolationMiddleware.FromRoute(http, "projectId"));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    public void FromRoute_ReturnsNull_ForInvalidRouteValue(string value)
    {
        var http = new DefaultHttpContext();
        http.Request.RouteValues["projectId"] = value;

        Assert.Null(TenantIsolationMiddleware.FromRoute(http, "projectId"));
    }

    [Fact]
    public void FromRoute_ReturnsNull_WhenRouteValueAbsent()
    {
        var http = new DefaultHttpContext();

        Assert.Null(TenantIsolationMiddleware.FromRoute(http, "projectId"));
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    public void FromHeader_ReturnsParsedId_ForValidHeaderValue(string value)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Project-Id"] = value;

        Assert.Equal(Guid.Parse(value), TenantIsolationMiddleware.FromHeader(http, "X-Project-Id"));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    public void FromHeader_ReturnsNull_ForInvalidHeaderValue(string value)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Project-Id"] = value;

        Assert.Null(TenantIsolationMiddleware.FromHeader(http, "X-Project-Id"));
    }

    [Fact]
    public void FromHeader_ReturnsNull_WhenHeaderAbsent()
    {
        var http = new DefaultHttpContext();

        Assert.Null(TenantIsolationMiddleware.FromHeader(http, "X-Project-Id"));
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    public void FromClaim_ReturnsParsedId_ForValidClaim(string value)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("project_id", value)], "Cookies"))
        };

        Assert.Equal(Guid.Parse(value), TenantIsolationMiddleware.FromClaim(http, "project_id"));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    public void FromClaim_ReturnsNull_ForInvalidClaim(string value)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("project_id", value)], "Cookies"))
        };

        Assert.Null(TenantIsolationMiddleware.FromClaim(http, "project_id"));
    }

    [Fact]
    public void FromClaim_ReturnsNull_WhenClaimAbsent()
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity("Cookies"))
        };

        Assert.Null(TenantIsolationMiddleware.FromClaim(http, "project_id"));
    }

    [Fact]
    public void IsMemberOf_True_WhenMembershipExists()
    {
        var member = ProjectMember.Create(Guid.NewGuid(), Guid.NewGuid(), MemberRole.Member);
        var members = new List<ProjectMember> { member };

        Assert.True(TenantIsolationMiddleware.IsMemberOf(members, member.ProjectId));
    }

    [Fact]
    public void IsMemberOf_False_WhenNoMembership()
    {
        var member = ProjectMember.Create(Guid.NewGuid(), Guid.NewGuid(), MemberRole.Member);
        var members = new List<ProjectMember> { member };

        Assert.False(TenantIsolationMiddleware.IsMemberOf(members, Guid.NewGuid()));
    }

    [Fact]
    public void FindMembership_ReturnsMember_WhenPresent()
    {
        var project = Guid.NewGuid();
        var member = ProjectMember.Create(project, Guid.NewGuid(), MemberRole.Owner);
        var members = new List<ProjectMember> { member };

        var found = TenantIsolationMiddleware.FindMembership(members, project);

        Assert.NotNull(found);
        Assert.Equal(project, found!.ProjectId);
    }

    [Fact]
    public void FindMembership_ReturnsNull_WhenAbsent()
    {
        var member = ProjectMember.Create(Guid.NewGuid(), Guid.NewGuid(), MemberRole.Member);
        var members = new List<ProjectMember> { member };

        Assert.Null(TenantIsolationMiddleware.FindMembership(members, Guid.NewGuid()));
    }

    [Fact]
    public void FindMembership_ReturnsNull_ForNullProjectId()
    {
        var member = ProjectMember.Create(Guid.NewGuid(), Guid.NewGuid(), MemberRole.Member);
        var members = new List<ProjectMember> { member };

        Assert.Null(TenantIsolationMiddleware.FindMembership(members, null));
    }

    [Fact]
    public async Task ResolveAdminFallbackOrgAsync_ReturnsOrg_ForExistingProjectWhenAdmin()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var project = Project.Create("A", null, org.Id);
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await TenantIsolationMiddleware.ResolveAdminFallbackOrgAsync(_db, isAdmin: true, project.Id);

        Assert.Equal(org.Id, result);
    }

    [Fact]
    public async Task ResolveAdminFallbackOrgAsync_ReturnsNull_ForMissingProject()
    {
        var result = await TenantIsolationMiddleware.ResolveAdminFallbackOrgAsync(_db, isAdmin: true, Guid.NewGuid());

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveAdminFallbackOrgAsync_ReturnsNull_ForNonAdmin()
    {
        var org = Org.Create("Org", null);
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var project = Project.Create("A", null, org.Id);
        _db.Projects.Add(project);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await TenantIsolationMiddleware.ResolveAdminFallbackOrgAsync(_db, isAdmin: false, project.Id);

        Assert.Null(result);
    }
    [Fact]
    public async Task FormerDeviceOwnerGetsOnlyExactRuntimeDetachTenantScope()
    {
        var org = Org.Create("Legacy runtime detach organization");
        var project = Project.Create("Legacy runtime detach project", null, org.Id);
        var owner = User.Create("former-runtime-owner", "former-runtime-owner@example.com", "hash");
        var outsider = User.Create("runtime-detach-outsider", "runtime-detach-outsider@example.com", "hash");
        var device = DaemonDevice.Create(
            "former-owner-device",
            owner.Id,
            "fingerprint-" + Guid.NewGuid().ToString("N"),
            "token-hash-" + Guid.NewGuid().ToString("N"),
            "bcd_test");
        var runtime = ProjectRuntime.Create(project.Id, device.Id, "/workspace/legacy");
        _db.Orgs.Add(org);
        _db.Users.AddRange(owner, outsider);
        _db.Projects.Add(project);
        _db.DaemonDevices.Add(device);
        _db.ProjectRuntimes.Add(runtime);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        static DefaultHttpContext DetachRequest(Guid projectId, Guid runtimeId, User user)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new Claim("isAdmin", "false")
                ], "Cookies"))
            };
            http.Request.Method = HttpMethods.Delete;
            http.Request.RouteValues["projectId"] = projectId.ToString("D");
            http.Request.RouteValues["id"] = runtimeId.ToString("D");
            http.SetEndpoint(new RouteEndpoint(
                _ => Task.CompletedTask,
                RoutePatternFactory.Parse("/v1/projects/{projectId:guid}/runtimes/{id:guid}"),
                0,
                new EndpointMetadataCollection(new HttpMethodMetadata([HttpMethods.Delete])),
                "Detach project runtime"));
            return http;
        }

        async Task<(Guid? ProjectId, Guid? OrgId)> ResolveAsync(DefaultHttpContext http)
        {
            var tenant = new TenantContext();
            var services = new ServiceCollection();
            services.AddScoped<ITenantContext>(_ => tenant);
            using var provider = services.BuildServiceProvider();
            http.RequestServices = provider;
            var middleware = new TenantIsolationMiddleware(_ => Task.CompletedTask);
            await middleware.InvokeAsync(http, _db);
            return (tenant.ProjectId, tenant.OrgId);
        }

        var ownerScope = await ResolveAsync(DetachRequest(project.Id, runtime.Id, owner));
        Assert.Equal(project.Id, ownerScope.ProjectId);
        Assert.Equal(org.Id, ownerScope.OrgId);

        var outsiderScope = await ResolveAsync(DetachRequest(project.Id, runtime.Id, outsider));
        Assert.Equal(Guid.Empty, outsiderScope.ProjectId);
        Assert.Equal(Guid.Empty, outsiderScope.OrgId);

        var diagnostics = DetachRequest(project.Id, runtime.Id, owner);
        diagnostics.Request.Method = HttpMethods.Get;
        diagnostics.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/v1/projects/{projectId:guid}/runtimes/{id:guid}/diagnostics"),
            0,
            new EndpointMetadataCollection(new HttpMethodMetadata([HttpMethods.Get])),
            "Get runtime diagnostics"));
        var diagnosticsScope = await ResolveAsync(diagnostics);
        Assert.Equal(Guid.Empty, diagnosticsScope.ProjectId);
        Assert.Equal(Guid.Empty, diagnosticsScope.OrgId);
    }

}
