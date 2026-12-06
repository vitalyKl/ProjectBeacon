namespace ProjectBeacon.Application.Tests;

using System.Text.Json;
using Application.Authorization;
using Application.Common;
using Application.Devices;
using Application.Identity;
using Application.Projects;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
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

    [Fact]
    public async Task RemovingProjectMember_RevokesRuntimeAndPendingCommandsButDoesNotPretendToStopClaimedWork()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var target = User.Create("runtime-revoked-member", "runtime-revoked-member@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(target);
            _db.ProjectMembers.Add(ProjectMember.Create(seed.Project.Id, target.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var device = await CreateOnlineRuntimeDeviceAsync(target, "runtime-revoked-device");
        var actor = RuntimeActor(target.Id, seed.Project.Id);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, target.Id, "/workspace/revoked-member", actor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        async Task<WorkstationCommandDto> QueueChatEnsureSessionAsync(string title)
        {
            var queued = await new EnqueueCommandHandler(Factory()).HandleAsync(
                new EnqueueCommandCommand(new EnqueueCommandRequest(
                    device.Id,
                    target.Id,
                    WorkstationCommandKind.ChatEnsureSession,
                    JsonSerializer.Serialize(new { title }),
                    seed.Project.Id)),
                TestContext.Current.CancellationToken);
            Assert.True(queued.Success, queued.Error);
            return queued.Value!;
        }

        var claimedCommand = await QueueChatEnsureSessionAsync("Already claimed");
        var pendingCommand = await QueueChatEnsureSessionAsync("Still pending");
        var claim = await new ClaimNextCommandHandler(Factory()).HandleAsync(
            new ClaimNextCommandCommand(new ClaimNextCommandRequest(device.Id, TimeSpan.Zero)),
            TestContext.Current.CancellationToken);
        Assert.True(claim.Success, claim.Error);
        Assert.Equal(claimedCommand.Id, claim.Value!.Id);
        Assert.Equal(WorkstationCommandStatus.Running, claim.Value.Status);

        TaskItem task;
        Subtask subtask;
        PipelineSession pipelineSession;
        WorkstationCommand pendingPipelineCommand;
        ApiToken runningHarnessToken;
        ApiToken pendingHarnessToken;
        using (TenantScope.EnterUnscoped())
        {
            task = TaskItem.Create("Pipeline tied to the revoked runtime", seed.Project.Id);
            task.StartPipeline();
            task.EnterExecuting();
            subtask = Subtask.Create("Run the assigned local work.", task.Id, seed.Project.Id);
            subtask.Start();
            pipelineSession = PipelineSession.Create(
                task.Id, seed.Project.Id, PipelineRole.Actor, "Execute the assigned work.", subtask.Id);
            pipelineSession.Launch();
            pendingPipelineCommand = WorkstationCommand.Create(
                device.Id,
                WorkstationCommandKind.RunPipelineSession,
                JsonSerializer.Serialize(new { sessionId = pipelineSession.Id }),
                seed.Project.Id,
                target.Id);
            runningHarnessToken = ApiToken.Create(
                "running-harness", "hash-running-harness", "bcn_run",
                seed.Project.Id, ApiTokenCapability.TaskRead, null, target.Id,
                ApiTokenClientKind.Harness, device.Id, claimedCommand.Id);
            pendingHarnessToken = ApiToken.Create(
                "pending-harness", "hash-pending-harness", "bcn_pen",
                seed.Project.Id, ApiTokenCapability.SessionDrive, null, target.Id,
                ApiTokenClientKind.Harness, device.Id, pendingPipelineCommand.Id);
            _db.Tasks.Add(task);
            _db.Subtasks.Add(subtask);
            _db.PipelineSessions.Add(pipelineSession);
            _db.WorkstationCommands.Add(pendingPipelineCommand);
            _db.ApiTokens.AddRange(runningHarnessToken, pendingHarnessToken);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using (TenantScope.EnterOrgScope(seed.Org.Id))
        using (TenantScope.EnterProjectScope(seed.Project.Id))
        {
            var removed = await new RemoveProjectMemberHandler(Factory(), new AuthorizationService())
                .HandleAsync(new RemoveProjectMemberCommand(
                    new RemoveProjectMemberRequest(seed.Project.Id, target.Id),
                    RuntimeActor(seed.ProjectOwner.Id, seed.Project.Id)),
                    TestContext.Current.CancellationToken);
            Assert.True(removed.Success, removed.Error);
        }

        using (TenantScope.EnterUnscoped())
        {
            Assert.False(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
                runtime => runtime.Id == attached.Value!.Id,
                TestContext.Current.CancellationToken));

            var claimed = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(command => command.Id == claimedCommand.Id, TestContext.Current.CancellationToken);
            var pending = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(command => command.Id == pendingCommand.Id, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Running, claimed.Status);
            Assert.Equal(WorkstationCommandStatus.Cancelled, pending.Status);
            Assert.NotNull(pending.CompletedAt);

            var pipelineCommand = await _db.WorkstationCommands.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(command => command.Id == pendingPipelineCommand.Id, TestContext.Current.CancellationToken);
            var failedSession = await _db.PipelineSessions.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(session => session.Id == pipelineSession.Id, TestContext.Current.CancellationToken);
            var failedSubtask = await _db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(item => item.Id == subtask.Id, TestContext.Current.CancellationToken);
            Assert.Equal(WorkstationCommandStatus.Cancelled, pipelineCommand.Status);
            Assert.Equal(SessionStatus.Failed, failedSession.Status);
            Assert.Equal(SubtaskStatus.Failed, failedSubtask.Status);

            var revokedTokens = await _db.ApiTokens.IgnoreQueryFilters().AsNoTracking()
                .Where(token => token.Id == runningHarnessToken.Id || token.Id == pendingHarnessToken.Id)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, revokedTokens.Count);
            Assert.All(revokedTokens, token => Assert.NotNull(token.RevokedAt));
        }
    }

    [Fact]
    public async Task DemotingOrganizationAdmin_RevokesRuntimeWhenNoDirectProjectMembershipRemains()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var device = await CreateOnlineRuntimeDeviceAsync(seed.OrgAdmin, "runtime-org-admin-device");
        var adminActor = RuntimeOrgActor(seed.OrgAdmin.Id, seed.Org.Id);
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, seed.OrgAdmin.Id, "/workspace/org-admin", adminActor)),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        using (TenantScope.EnterOrgScope(seed.Org.Id))
        {
            var demoted = await new ChangeOrgMemberRoleHandler(Factory(), new AuthorizationService())
                .HandleAsync(new ChangeOrgMemberRoleCommand(
                    new ChangeOrgMemberRoleRequest(seed.Org.Id, seed.OrgAdmin.Id, MemberRole.Member),
                    RuntimeOrgActor(seed.OrgOwner.Id, seed.Org.Id)),
                    TestContext.Current.CancellationToken);
            Assert.True(demoted.Success, demoted.Error);
            Assert.Equal(MemberRole.Member, demoted.Value!.Role);
        }

        using (TenantScope.EnterUnscoped())
        {
            Assert.False(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
                runtime => runtime.Id == attached.Value!.Id,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task RemovingOrganizationMembership_PreservesRuntimeWhenDirectProjectMembershipRemains()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        using (TenantScope.EnterUnscoped())
        {
            _db.ProjectMembers.Add(ProjectMember.Create(
                seed.Project.Id, seed.OrgAdmin.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var device = await CreateOnlineRuntimeDeviceAsync(seed.OrgAdmin, "runtime-org-admin-direct-member");
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, seed.OrgAdmin.Id, "/workspace/direct-member",
                RuntimeActor(seed.OrgAdmin.Id, seed.Project.Id))),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        using (TenantScope.EnterOrgScope(seed.Org.Id))
        {
            var removed = await new RemoveOrgMemberHandler(Factory(), new AuthorizationService())
                .HandleAsync(new RemoveOrgMemberCommand(
                    new RemoveOrgMemberRequest(seed.Org.Id, seed.OrgAdmin.Id),
                    RuntimeOrgActor(seed.OrgOwner.Id, seed.Org.Id)),
                    TestContext.Current.CancellationToken);
            Assert.True(removed.Success, removed.Error);
        }

        using (TenantScope.EnterUnscoped())
        {
            Assert.True(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
                member => member.ProjectId == seed.Project.Id && member.UserId == seed.OrgAdmin.Id,
                TestContext.Current.CancellationToken));
            Assert.True(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
                runtime => runtime.Id == attached.Value!.Id,
                TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task DeviceOwnerCanDetachLegacyRuntimeAfterProjectMembershipWasRemoved()
    {
        var seed = await SeedOrganizationRuntimeActorsAsync();
        var target = User.Create("runtime-former-member", "runtime-former-member@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(target);
            _db.ProjectMembers.Add(ProjectMember.Create(seed.Project.Id, target.Id, MemberRole.Member));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var device = await CreateOnlineRuntimeDeviceAsync(target, "runtime-former-device");
        var attached = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(
                seed.Project.Id, device.Id, target.Id, "/workspace/former-member",
                RuntimeActor(target.Id, seed.Project.Id))),
            TestContext.Current.CancellationToken);
        Assert.True(attached.Success, attached.Error);

        // Simulate a binding left behind by a server version predating automatic revocation.
        using (TenantScope.EnterUnscoped())
        {
            var membership = await _db.ProjectMembers.IgnoreQueryFilters()
                .SingleAsync(member => member.ProjectId == seed.Project.Id && member.UserId == target.Id,
                    TestContext.Current.CancellationToken);
            _db.ProjectMembers.Remove(membership);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var detached = await new DetachRuntimeHandler(Factory()).HandleAsync(
            new DetachRuntimeCommand(new DetachRuntimeRequest(
                seed.Project.Id, attached.Value!.Id, target.Id,
                RuntimeActor(target.Id, seed.Project.Id))),
            TestContext.Current.CancellationToken);
        Assert.True(detached.Success, detached.Error);

        using (TenantScope.EnterUnscoped())
        {
            Assert.False(await _db.ProjectRuntimes.IgnoreQueryFilters().AnyAsync(
                runtime => runtime.Id == attached.Value.Id,
                TestContext.Current.CancellationToken));
        }
    }
}
