namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Application.Common;
using Application.Devices;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

public sealed partial class DeviceHandlerTests
{
    private async Task<(Org Org, Project Project, User ProjectOwner, User OrgOwner, User OrgAdmin, User OrgMember)>
        SeedOrganizationRuntimeActorsAsync()
    {
        using (TenantScope.EnterUnscoped())
        {
            var orgOwner = User.Create("runtime-org-owner", "runtime-org-owner@beacon.local", "hash");
            var orgAdmin = User.Create("runtime-org-admin", "runtime-org-admin@beacon.local", "hash");
            var orgMember = User.Create("runtime-org-member", "runtime-org-member@beacon.local", "hash");
            var projectOwner = User.Create("runtime-project-owner", "runtime-project-owner@beacon.local", "hash");
            var org = Org.Create("Runtime authorization organization");
            _db.Users.AddRange(orgOwner, orgAdmin, orgMember, projectOwner);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

            var project = Project.Create("Runtime authorization project", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, projectOwner.Id, MemberRole.Owner));
            _db.OrgMembers.AddRange(
                OrgMember.Create(org.Id, orgOwner.Id, MemberRole.Owner),
                OrgMember.Create(org.Id, orgAdmin.Id, MemberRole.Admin),
                OrgMember.Create(org.Id, orgMember.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
            return (org, project, projectOwner, orgOwner, orgAdmin, orgMember);
        }
    }

    private static ActorContext RuntimeOrgActor(Guid userId, Guid orgId) =>
        new(ActorType.Human, userId, false, null, null, null, orgId, ApiTokenCapability.None);

    private async Task<DaemonDevice> CreateOnlineRuntimeDeviceAsync(User owner, string name)
    {
        var device = DaemonDevice.Create(
            name,
            owner.Id,
            "fp-" + Guid.NewGuid().ToString("N"),
            "hash-" + Guid.NewGuid().ToString("N"),
            "bcd_" + Guid.NewGuid().ToString("N")[..8]);
        using (TenantScope.EnterUnscoped())
        {
            _db.DaemonDevices.Add(device);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var beat = await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(device.Id, "{}", "{}")),
            TestContext.Current.CancellationToken);
        Assert.True(beat.Success, beat.Error);
        return device;
    }

    [Theory]
    [InlineData(MemberRole.Owner)]
    [InlineData(MemberRole.Admin)]
    public async Task OrganizationOwnerAndAdminCanAttachAndListOwnRuntimeWithoutProjectMembership(MemberRole role)
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var actorUser = role == MemberRole.Owner ? seed.OrgOwner : seed.OrgAdmin;
        var actor = RuntimeOrgActor(actorUser.Id, seed.Org.Id);
        var device = await CreateOnlineRuntimeDeviceAsync(actorUser, $"runtime-{role}");

        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, actorUser.Id, "/workspace/org-managed", actor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        var listed = await new ListRuntimesHandler(Factory()).HandleAsync(
            new ListRuntimesCommand(new ListRuntimesRequest(seed.Project.Id, actor)),
            TestContext.Current.CancellationToken);
        Assert.True(listed.Success, listed.Error);
        var summary = Assert.Single(listed.Value!);
        Assert.Equal(device.Id, summary.DeviceId);
        Assert.Equal(device.Name, summary.DeviceName);
        Assert.DoesNotContain(summary.GetType().GetProperties(), property =>
            string.Equals(property.Name, "LocalRoot", StringComparison.Ordinal));

        var diagnostics = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(
                seed.Project.Id, attached.Value!.Id, actor)),
            TestContext.Current.CancellationToken);
        Assert.True(diagnostics.Success, diagnostics.Error);
        Assert.Equal("/workspace/org-managed", diagnostics.Value!.LocalRoot);

        var detached = await new DetachRuntimeHandler(Factory()).HandleAsync(
            new DetachRuntimeCommand(new DetachRuntimeRequest(
                seed.Project.Id, attached.Value.Id, actorUser.Id, actor)),
            TestContext.Current.CancellationToken);
        Assert.True(detached.Success, detached.Error);
    }

    [Fact]
    public async Task ProjectMemberCanAttachAndUseOwnRuntimeButCannotReadAnotherDeviceLocalRoot()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var projectMember = User.Create(
            "runtime-direct-member", "runtime-direct-member@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(projectMember);
            _db.ProjectMembers.Add(ProjectMember.Create(
                seed.Project.Id, projectMember.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var actor = RuntimeActor(projectMember.Id, seed.Project.Id);
        var device = await CreateOnlineRuntimeDeviceAsync(projectMember, "runtime-member-device");
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, projectMember.Id, "/workspace/member-owned", actor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        var listed = await new ListRuntimesHandler(Factory()).HandleAsync(
            new ListRuntimesCommand(new ListRuntimesRequest(seed.Project.Id, actor)),
            TestContext.Current.CancellationToken);
        Assert.True(listed.Success, listed.Error);
        Assert.Single(listed.Value!);

        var anotherDevice = await CreateOnlineRuntimeDeviceAsync(seed.ProjectOwner, "runtime-owner-device");
        var ownerRuntime = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, anotherDevice.Id, seed.ProjectOwner.Id,
                "/workspace/owner-private", RuntimeActor(seed.ProjectOwner.Id, seed.Project.Id))),
            TestContext.Current.CancellationToken);
        Assert.True(ownerRuntime.Success, ownerRuntime.Error);

        var denied = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(
                seed.Project.Id, ownerRuntime.Value!.Id, actor)),
            TestContext.Current.CancellationToken);
        Assert.False(denied.Success);
        Assert.Equal(ErrorKind.Forbidden, denied.Kind);
    }

    [Fact]
    public async Task OrganizationAdminCanInspectAndDetachAnotherUsersRuntime()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var ownerDevice = await CreateOnlineRuntimeDeviceAsync(seed.ProjectOwner, "project-owner-runtime-device");
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, ownerDevice.Id, seed.ProjectOwner.Id,
                "/workspace/project-owner-private", RuntimeActor(seed.ProjectOwner.Id, seed.Project.Id))),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        var adminActor = RuntimeOrgActor(seed.OrgAdmin.Id, seed.Org.Id);
        var diagnostics = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(
                seed.Project.Id, attached.Value!.Id, adminActor)),
            TestContext.Current.CancellationToken);
        Assert.True(diagnostics.Success, diagnostics.Error);
        Assert.Equal("/workspace/project-owner-private", diagnostics.Value!.LocalRoot);

        var detached = await new DetachRuntimeHandler(Factory()).HandleAsync(
            new DetachRuntimeCommand(new DetachRuntimeRequest(
                seed.Project.Id, attached.Value.Id, seed.OrgAdmin.Id, adminActor)),
            TestContext.Current.CancellationToken);
        Assert.True(detached.Success, detached.Error);
    }

    [Fact]
    public async Task OrganizationMemberWithoutProjectMembershipCannotSeeOrManageRuntimeBindings()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var memberActor = RuntimeOrgActor(seed.OrgMember.Id, seed.Org.Id);
        var memberDevice = await CreateOnlineRuntimeDeviceAsync(seed.OrgMember, "org-member-device");

        var attach = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, memberDevice.Id, seed.OrgMember.Id, "/workspace/member", memberActor)),
            TestContext.Current.CancellationToken);
        Assert.False(attach.Success);
        Assert.Equal(ErrorKind.Forbidden, attach.Kind);

        var list = await new ListRuntimesHandler(Factory()).HandleAsync(
            new ListRuntimesCommand(new ListRuntimesRequest(seed.Project.Id, memberActor)),
            TestContext.Current.CancellationToken);
        Assert.False(list.Success);
        Assert.Equal(ErrorKind.Forbidden, list.Kind);
    }

    [Fact]
    public async Task OrganizationAdminCannotAttachAnotherUsersDevice()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var device = await CreateOnlineRuntimeDeviceAsync(seed.ProjectOwner, "project-owner-device");
        var actor = RuntimeOrgActor(seed.OrgAdmin.Id, seed.Org.Id);

        var result = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, seed.OrgAdmin.Id, "/workspace/other-user-device", actor)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Device not found.", result.Error);
        using (TenantScope.EnterUnscoped())
        {
            Assert.False(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
                runtime => runtime.ProjectId == seed.Project.Id && runtime.DeviceId == device.Id,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task OrganizationMemberCannotDetachOrReadDiagnosticsForAnotherOwnersRuntime()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var device = await CreateOnlineRuntimeDeviceAsync(seed.ProjectOwner, "project-owner-device");
        var ownerActor = RuntimeActor(seed.ProjectOwner.Id, seed.Project.Id);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, seed.ProjectOwner.Id, "/workspace/private-owner", ownerActor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        var memberActor = RuntimeOrgActor(seed.OrgMember.Id, seed.Org.Id);
        var diagnostics = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(
                seed.Project.Id, attached.Value!.Id, memberActor)),
            TestContext.Current.CancellationToken);
        Assert.False(diagnostics.Success);
        Assert.Equal(ErrorKind.NotFound, diagnostics.Kind);

        var detached = await new DetachRuntimeHandler(Factory()).HandleAsync(
            new DetachRuntimeCommand(new DetachRuntimeRequest(
                seed.Project.Id, attached.Value.Id, seed.OrgMember.Id, memberActor)),
            TestContext.Current.CancellationToken);
        Assert.False(detached.Success);
        Assert.Equal(ErrorKind.NotFound, detached.Kind);

        using (TenantScope.EnterUnscoped())
        {
            Assert.True(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
                runtime => runtime.Id == attached.Value.Id, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task OrganizationAdminCannotReadRuntimeDiagnosticsThroughAnotherProjectRoute()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var actor = RuntimeOrgActor(seed.OrgAdmin.Id, seed.Org.Id);
        var device = await CreateOnlineRuntimeDeviceAsync(seed.OrgAdmin, "runtime-admin-device");
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, seed.OrgAdmin.Id, "/workspace/managed", actor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        var wrongProject = Project.Create("Other project", null, seed.Org.Id);
        using (TenantScope.EnterUnscoped())
        {
            _db.Projects.Add(wrongProject);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var diagnostics = await new GetRuntimeDiagnosticsHandler(Factory()).HandleAsync(
            new GetRuntimeDiagnosticsCommand(new GetRuntimeDiagnosticsRequest(
                wrongProject.Id, attached.Value!.Id, actor)),
            TestContext.Current.CancellationToken);
        Assert.False(diagnostics.Success);
        Assert.Equal(ErrorKind.NotFound, diagnostics.Kind);
    }
}
