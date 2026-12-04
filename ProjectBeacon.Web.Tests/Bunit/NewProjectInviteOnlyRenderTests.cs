using Bunit;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Application.Projects;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class NewProjectInviteOnlyRenderTests : BUnitRenderBase
{
    public NewProjectInviteOnlyRenderTests()
    {
        Bunit.Services.AddScoped<IAuthorizationService, AuthorizationService>();
        Bunit.Services.AddSingleton<ITenantContext>(services =>
            services.GetRequiredService<TenantContext>());
        Bunit.Services.AddTransient<CreateProjectHandler>(services => new CreateProjectHandler(
            services.GetRequiredService<IBeaconDbFactory>(),
            services.GetRequiredService<IAuthorizationService>(),
            services.GetRequiredService<ITenantContext>()));
    }

    [Fact]
    public void OrganizationOwner_CanCreateProjectOnlyInsideProvisionedOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("Create this project in the current organization (Acme)", cut.Markup);
        Assert.Contains("The project will be added to this organization.", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.DoesNotContain("Organizations are provisioned by the ProjectBeacon platform operator", cut.Markup);
        Assert.False(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));
    }

    [Fact]
    public void OrganizationMemberWithoutAdminRights_CannotCreateAProjectOrOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("Organizations are provisioned by the ProjectBeacon platform operator", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.True(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));
    }
}
