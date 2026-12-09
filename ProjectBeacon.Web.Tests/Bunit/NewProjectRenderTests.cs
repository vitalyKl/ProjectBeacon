using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Identity;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Application.Projects;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class NewProjectRenderTests : BUnitRenderBase
{
    public NewProjectRenderTests()
    {
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AUTH_LOCAL_INVITE_ONLY"] = "false"
            })
            .Build());
        Bunit.Services.AddScoped<IAuthorizationService, AuthorizationService>();
        Bunit.Services.AddTransient<ListAdministrableOrgsHandler>(services =>
            new ListAdministrableOrgsHandler(services.GetRequiredService<IBeaconDbFactory>()));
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

        Assert.Contains("Organization to create the project in", cut.Markup);
        Assert.Contains("Acme", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.Contains("Create a new organization instead", cut.Markup);
    }

    [Fact]
    public void NewProject_OrganizationMemberCannotChooseCurrentOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.DoesNotContain("create-project-org-select", cut.Markup);
        Assert.Contains("Organization name", cut.Markup);
    }

    [Fact]
    public async Task NewProject_SelectingCreateNewOrganizationShowsOrganizationNameField()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Admin));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.Contains("Only active organizations where you have Owner or Admin rights are listed.", cut.Markup);
        var checkbox = cut.FindComponent<MudBlazor.MudCheckBox<bool>>();
        await cut.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(true));

        Assert.Contains("Organization name", cut.Markup);
    }
}
