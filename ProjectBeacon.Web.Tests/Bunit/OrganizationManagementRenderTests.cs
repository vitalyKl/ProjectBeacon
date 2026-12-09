using Bunit;
using Bunit.TestDoubles;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Organizations;
using ProjectBeacon.Application.Persistence;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class OrganizationManagementRenderTests : BUnitRenderBase
{
    public OrganizationManagementRenderTests()
    {
        Bunit.Services.AddSingleton<IAuthorizationService, AuthorizationService>();
        Bunit.Services.AddSingleton<ITenantContext>(services => services.GetRequiredService<TenantContext>());
        Bunit.Services.AddScoped<IOrganizationDataExportService, AvailableOrganizationDataExportService>();
    }

    [Fact]
    public void OrganizationOwner_CanManageProfileMembersAndInvitations()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Organizations.Organization>();

        Assert.Contains("Organization profile", cut.Markup);
        Assert.Contains("Members", cut.Markup);
        Assert.Contains("tester", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='organization-member-role-editable']"));
        Assert.Single(cut.FindAll("[data-testid='organization-member-role-readonly']"));
        Assert.Contains("Invitations", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='organization-leave']"));
        Assert.Single(cut.FindAll("[data-testid='organization-save']"));
        Assert.Single(cut.FindAll("[data-testid='organization-invite-create']"));
        Assert.Single(cut.FindAll("[data-testid='organization-export']"));
    }

    [Fact]
    public void OrganizationMember_CanReadProfileButCannotEnumerateOrManageMembers()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Organizations.Organization>();

        Assert.Contains("Organization profile", cut.Markup);
        Assert.Contains("Only organization owners and administrators", cut.Markup);
        Assert.DoesNotContain("organization-members-panel", cut.Markup);
        Assert.DoesNotContain("organization-invites-panel", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='organization-leave']"));
        Assert.Empty(cut.FindAll("[data-testid='organization-save']"));
        Assert.Empty(cut.FindAll("[data-testid='organization-invite-create']"));
    }

    [Fact]
    public void ProjectMemberWithoutOrganizationMembership_CannotOpenOrganizationManagement()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var projectOwner = DbContext.ProjectMembers.Single(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner);
        DbContext.ProjectMembers.Remove(projectOwner);
        DbContext.ProjectMembers.Add(ProjectBeacon.Domain.Entities.Projects.ProjectMember.Create(
            project.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Organizations.Organization>();

        Assert.Contains("organization-unavailable", cut.Markup);
        Assert.DoesNotContain("organization-members-panel", cut.Markup);
        Assert.DoesNotContain("organization-invites-panel", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='organization-leave']"));
    }

    [Fact]
    public void OrganizationMemberWithoutProjectMembership_CanReadProfileAndLeaveOnly()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        var unrelatedOrg = ProjectBeacon.Domain.Entities.Identity.Org.Create("Unrelated organization");
        var secondMemberOrg = ProjectBeacon.Domain.Entities.Identity.Org.Create("Second member organization");
        DbContext.Orgs.AddRange(unrelatedOrg, secondMemberOrg);
        DbContext.ProjectMembers.RemoveRange(
            DbContext.ProjectMembers.Where(item => item.UserId == user.Id));
        DbContext.OrgMembers.AddRange(
            OrgMember.Create(org.Id, user.Id, MemberRole.Member),
            OrgMember.Create(secondMemberOrg.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        // Simulate an authenticated Org Member whose circuit has no selected project
        // or organization claim. Organization discovery must rely on exact membership.
        var auth = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new System.Security.Claims.Claim(
                    System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString()),
                new System.Security.Claims.Claim("isAdmin", "false")
            },
            "TestAuth");

        var cut = Bunit.RenderComponent<Features.Organizations.Organization>();

        Assert.Contains("Organization profile", cut.Markup);
        Assert.Contains("Acme", cut.Markup);
        Assert.DoesNotContain("Unrelated organization", cut.Markup);
        Assert.Contains("Second member organization", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='organization-switcher']"));
        Assert.DoesNotContain("organization-members-panel", cut.Markup);
        Assert.DoesNotContain("organization-invites-panel", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='organization-leave']"));
        Assert.Empty(cut.FindAll("[data-testid='organization-save']"));
        Assert.Empty(cut.FindAll("[data-testid='organization-invite-create']"));
    }

    [Fact]
    public void OrganizationAdmin_CanManageMembersButCannotGrantOwner()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        var target = User.Create("organization-admin-target", "organization-admin-target@example.test", "pw_hashed");
        DbContext.Users.Add(target);
        DbContext.OrgMembers.AddRange(
            OrgMember.Create(org.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(org.Id, target.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Organizations.Organization>();

        Assert.Contains("Members", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='organization-member-role-editable']"));
        Assert.Single(cut.FindAll("[data-testid='organization-member-role-readonly']"));
        Assert.Contains("Admin", cut.Find("[data-testid='organization-member-role-readonly']").TextContent);
        Assert.Single(cut.FindAll("[data-testid='organization-leave']"));
        Assert.Single(cut.FindAll("[data-testid='organization-save']"));
        Assert.Single(cut.FindAll("[data-testid='organization-invite-create']"));
        Assert.Equal("false", cut.Find("[data-testid='organization-invites-panel']").GetAttribute("data-can-grant-owner"));
    }
}

internal sealed class AvailableOrganizationDataExportService : IOrganizationDataExportService
{
    public Task<bool> CanExportAsync(
        Guid orgId,
        ActorContext actor,
        CancellationToken ct = default) =>
        Task.FromResult(true);

    public Task<Result<OrganizationDataExport>> ExportAsync(
        Guid orgId,
        ActorContext actor,
        CancellationToken ct = default) =>
        throw new NotImplementedException();
}
