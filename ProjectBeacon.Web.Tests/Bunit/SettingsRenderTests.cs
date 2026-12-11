using System.Globalization;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class SettingsRenderTests : BUnitRenderBase
{
    public SettingsRenderTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
    }

    [Fact]
    public void ProjectMcpServers_RendersForProjectOwner()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var authProvider = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
        authProvider.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString())
            },
            "TestAuth");

        var cut = Bunit.RenderComponent<Features.Agents.ProjectMcpServers>(parameters =>
            parameters.Add(component => component.ProjectId, project.Id));

        Assert.Contains("beacon-panel", cut.Markup);
    }

    [Fact]
    public void ProjectManage_HidesGitSyncActionsFromProjectMember()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var ownerMembership = DbContext.ProjectMembers.Single();
        DbContext.ProjectMembers.Remove(ownerMembership);
        DbContext.ProjectMembers.Add(ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
            project.Id, user.Id, ProjectBeacon.Domain.Enums.MemberRole.Member));
        var otherProject = ProjectBeacon.Domain.Entities.Projects.Project.Create(
            "Other member project", null, project.OrgId);
        DbContext.Projects.Add(otherProject);
        DbContext.ProjectMembers.Add(ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
            otherProject.Id, user.Id, ProjectBeacon.Domain.Enums.MemberRole.Member));

        var device = DbContext.Set<ProjectBeacon.Domain.Entities.Devices.DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectBeacon.Domain.Entities.Devices.ProjectRuntime.Create(
            project.Id, device.Id, "/workspace/project"));
        DbContext.SaveChanges();

        var authProvider = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
        authProvider.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new System.Security.Claims.Claim("isAdmin", "false"),
                new System.Security.Claims.Claim("project_id", project.Id.ToString("D")),
                new System.Security.Claims.Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.DoesNotContain("Check status", cut.Markup);
        Assert.DoesNotContain("Synchronize", cut.Markup);
        Assert.DoesNotContain("project-settings-save-project", cut.Markup);
        Assert.DoesNotContain("project-settings-delete-project", cut.Markup);
        Assert.DoesNotContain("project-list-delete", cut.Markup);
        Assert.DoesNotContain("project-members-invite-controls", cut.Markup);
        Assert.DoesNotContain("project-members-pending-invites", cut.Markup);
        Assert.DoesNotContain("project-members-panel", cut.Markup);
        Assert.Contains("project-members-restricted", cut.Markup);
        Assert.Contains("Only a project Owner or Admin can synchronize this repository.", cut.Markup);
    }


    [Fact]
    public void ProjectManage_ShowsEveryRuntimeAndOwnerDetachActionsWithoutLocalPaths()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var firstDevice = DbContext.Set<ProjectBeacon.Domain.Entities.Devices.DaemonDevice>().Single();
        firstDevice.Rename("runtime-first-device");
        firstDevice.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        var secondDevice = ProjectBeacon.Domain.Entities.Devices.DaemonDevice.Create(
            "runtime-second-device",
            user.Id,
            "runtime-second-fingerprint-" + Guid.NewGuid().ToString("N"),
            "runtime-second-token-hash-" + Guid.NewGuid().ToString("N"),
            "bcd_second");
        secondDevice.Heartbeat(probeJson: """{"capabilities":["git-auto-sync-v1"]}""");

        DbContext.DaemonDevices.Add(secondDevice);
        DbContext.ProjectRuntimes.AddRange(
            ProjectBeacon.Domain.Entities.Devices.ProjectRuntime.Create(
                project.Id, firstDevice.Id, "/workspace/first-private-root"),
            ProjectBeacon.Domain.Entities.Devices.ProjectRuntime.Create(
                project.Id, secondDevice.Id, "/workspace/second-private-root"));
        DbContext.SaveChanges();

        var authProvider = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
        authProvider.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new System.Security.Claims.Claim("isAdmin", "false"),
                new System.Security.Claims.Claim("project_id", project.Id.ToString("D")),
                new System.Security.Claims.Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.Contains("runtime-first-device", cut.Markup);
        Assert.Contains("runtime-second-device", cut.Markup);
        var runtimeList = cut.Find("[data-testid='project-runtime-list']");
        Assert.Equal(2, runtimeList.QuerySelectorAll("tbody tr").Length);
        Assert.Equal(2, runtimeList.QuerySelectorAll("button").Length);
        Assert.DoesNotContain("/workspace/first-private-root", runtimeList.InnerHtml);
        Assert.DoesNotContain("/workspace/second-private-root", runtimeList.InnerHtml);
    }

    [Fact]
    public void ProjectManage_ShowsGitSyncActionsToProjectOwner()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var otherProject = ProjectBeacon.Domain.Entities.Projects.Project.Create(
            "Other owner project", null, project.OrgId);
        DbContext.Projects.Add(otherProject);
        DbContext.ProjectMembers.Add(ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
            otherProject.Id, user.Id, ProjectBeacon.Domain.Enums.MemberRole.Owner));
        var device = DbContext.Set<ProjectBeacon.Domain.Entities.Devices.DaemonDevice>().Single();
        device.Heartbeat(probeJson: """{"capabilities":["git-sync-v1"]}""");
        DbContext.ProjectRuntimes.Add(ProjectBeacon.Domain.Entities.Devices.ProjectRuntime.Create(
            project.Id, device.Id, "/workspace/project"));
        DbContext.SaveChanges();

        var authProvider = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
        authProvider.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new System.Security.Claims.Claim("isAdmin", "false"),
                new System.Security.Claims.Claim("project_id", project.Id.ToString("D")),
                new System.Security.Claims.Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.Contains("Check status", cut.Markup);
        Assert.Contains("Synchronize", cut.Markup);
        Assert.Contains("project-settings-save-project", cut.Markup);
        Assert.DoesNotContain("project-settings-delete-project", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='project-list-delete']"));
        Assert.DoesNotContain("project-settings-trash", cut.Markup);
        Assert.Contains("project-members-panel", cut.Markup);
        Assert.Contains("project-members-invite-controls", cut.Markup);
    }

    [Fact]
    public void ProjectManage_ConfirmsProjectOwnerCanGrantOwner()
    {
        var project = DbContext.Projects.Single();
        var target = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "role-target", "role-target@example.test", "pw_hashed");
        DbContext.Users.Add(target);
        DbContext.ProjectMembers.Add(ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
            project.Id, target.Id, ProjectBeacon.Domain.Enums.MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        var panel = cut.Find("[data-testid='project-members-panel']");
        Assert.Equal("true", panel.GetAttribute("data-can-grant-owner"));
        Assert.Single(cut.FindAll("[data-testid='project-member-role-editable']"));
        Assert.Single(cut.FindAll("[data-testid='project-member-role-readonly']"));
    }

    [Fact]
    public void ProjectManage_DoesNotAllowProjectAdminToGrantOwner()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var currentMembership = DbContext.ProjectMembers.Single();
        DbContext.ProjectMembers.Remove(currentMembership);

        var owner = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "role-owner", "role-owner@example.test", "pw_hashed");
        var target = ProjectBeacon.Domain.Entities.Identity.User.Create(
            "role-target", "role-target@example.test", "pw_hashed");
        DbContext.Users.AddRange(owner, target);
        DbContext.ProjectMembers.AddRange(
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
                project.Id, user.Id, ProjectBeacon.Domain.Enums.MemberRole.Admin),
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
                project.Id, owner.Id, ProjectBeacon.Domain.Enums.MemberRole.Owner),
            ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
                project.Id, target.Id, ProjectBeacon.Domain.Enums.MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        var panel = cut.Find("[data-testid='project-members-panel']");
        Assert.Equal("false", panel.GetAttribute("data-can-grant-owner"));
        // The Member row remains editable; the existing Owner row is read-only for an Admin.
        Assert.Single(cut.FindAll("[data-testid='project-member-role-editable']"));
        Assert.Equal(2, cut.FindAll("[data-testid='project-member-role-readonly']").Count);
    }

    [Fact]
    public void Settings_RendersPage()
    {
        var cut = Bunit.RenderComponent<Features.Settings.Settings>();

        Assert.Contains("<div", cut.Markup);
    }

    [Fact]
    public void Settings_RendersDeviceSection()
    {
        var cut = Bunit.RenderComponent<Features.Settings.Workstations>();

        Assert.Contains("Device", cut.Markup);
    }

    [Fact]
    public void Workstations_RendersTaskWorkspaceControlsAndProjectMergePolicyLink()
    {
        var cut = Bunit.RenderComponent<Features.Settings.Workstations>();

        Assert.Contains("Task workspace", cut.Markup);
        Assert.Contains("Workspace mode", cut.Markup);
        Assert.Contains("Persistent task branches", cut.Markup);
        Assert.Contains("Merged worktree retention (days)", cut.Markup);
        Assert.Contains("href=\"/project/settings\"", cut.Markup);
    }

    [Fact]
    public void ProjectManage_GroupsSectionsIntoPermissionAwareTabs()
    {
        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.Contains("data-testid=\"project-settings-tabs\"", cut.Markup);
        Assert.Contains("project-settings-general-tab", cut.Markup);
        Assert.Contains("project-settings-delivery-tab", cut.Markup);
        Assert.Contains("project-settings-governance-tab", cut.Markup);
        Assert.Contains("project-settings-runtime-tab", cut.Markup);
        Assert.Contains("project-settings-members-tab", cut.Markup);
    }

    [Fact]
    public void Settings_RendersAccountNotProject()
    {
        var cut = Bunit.RenderComponent<Features.Settings.Settings>();

        Assert.Contains("Account", cut.Markup);
        Assert.Contains("Appearance", cut.Markup);
        Assert.Contains("Dark", cut.Markup);
        Assert.Contains("Light", cut.Markup);
        Assert.Contains("System", cut.Markup);
        Assert.Contains("Current password", cut.Markup);
        Assert.Contains("Change password", cut.Markup);
        Assert.DoesNotContain("ProjectFolder", cut.Markup);
        Assert.DoesNotContain("Members", cut.Markup);
        Assert.DoesNotContain("InviteMember", cut.Markup);
    }

    [Fact]
    public void Settings_GroupsPreferencesAccountSecurityAndAiChat()
    {
        var cut = Bunit.RenderComponent<Features.Settings.Settings>();

        Assert.Contains("settings-preferences-tab", cut.Markup);
        Assert.Contains("settings-account-security-tab", cut.Markup);
        Assert.Contains("settings-ai-chat-tab", cut.Markup);
        Assert.DoesNotContain("settings-organization-data-tab", cut.Markup);
        Assert.DoesNotContain("/export.zip", cut.Markup);
        Assert.DoesNotContain("beacon-section-nav", cut.Markup);
    }
}
