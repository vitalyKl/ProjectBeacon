using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Application.Projects;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class NewProjectRenderTests : BUnitRenderBase
{
    public NewProjectRenderTests()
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
    public void NewProject_OrganizationOwnerCanChooseCurrentOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("Acme", cut.Markup);
        Assert.Contains("The project will be added to this organization.", cut.Markup);
        Assert.Contains("operator-provisioned-organization", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
    }

    [Fact]
    public void NewProject_OrganizationMemberCannotChooseCurrentOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.DoesNotContain("Create this project in the current organization (Acme)", cut.Markup);
        Assert.Contains("Only an organization Owner or Admin can create a project here.", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
    }

    [Fact]
    public void NewProject_SaaSInviteOnlyDefaultsToTheCurrentManagedOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Admin));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("operator-provisioned-organization", cut.Markup);
        Assert.Contains("Acme", cut.Markup);
        Assert.Contains("The project will be added to this organization.", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
    }

    [Fact]
    public void NewProject_TestOnlySelfServiceOptOutKeepsNewOrganizationFlow()
    {
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AUTH_LOCAL_INVITE_ONLY"] = "false"
            })
            .Build());

        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("Create this project in the current organization (Acme)", cut.Markup);
        Assert.Contains("Organization name", cut.Markup);
        Assert.DoesNotContain("operator-provisioned-organization", cut.Markup);
    }
}
