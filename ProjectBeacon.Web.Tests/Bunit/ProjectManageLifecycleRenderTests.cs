using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ProjectManageLifecycleRenderTests : BUnitRenderBase
{
    [Fact]
    public void ProjectOwnerWithoutOrganizationOwnership_CannotDeleteOrViewTrash()
    {
        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.Empty(cut.FindAll("[data-testid='project-settings-delete-project']"));
        Assert.Empty(cut.FindAll("[data-testid='project-list-delete']"));
        Assert.Empty(cut.FindAll("[data-testid='project-trash']"));
    }

    [Fact]
    public void OrganizationOwner_CanDeleteAndRestoreProjectsFromTrash()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));

        var deleted = Project.Create("Deleted sample", null, org.Id);
        deleted.SoftDelete(DateTime.UtcNow);
        DbContext.Projects.Add(deleted);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.Single(cut.FindAll("[data-testid='project-settings-delete-project']"));
        Assert.Single(cut.FindAll("[data-testid='project-trash']"));
        Assert.Contains("Deleted sample", cut.Markup);
        Assert.Single(cut.FindAll("[data-testid='project-trash-restore']"));
    }

    [Fact]
    public void ProjectSettings_DeliveryDeepLinkSelectsDeliveryTab()
    {
        Bunit.Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/project/settings?tab=delivery");

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        cut.WaitForAssertion(() =>
            Assert.Equal(
                "delivery",
                cut.Find("[data-testid='project-settings-tabs']").GetAttribute("data-active-tab")));
    }

    [Fact]
    public void OrganizationAdmin_CannotDeleteOrViewTrash()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Admin));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.ProjectManage>();

        Assert.Empty(cut.FindAll("[data-testid='project-settings-delete-project']"));
        Assert.Empty(cut.FindAll("[data-testid='project-trash']"));
    }
}
