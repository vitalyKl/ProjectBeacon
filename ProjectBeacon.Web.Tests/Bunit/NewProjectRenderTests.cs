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
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AUTH_LOCAL_INVITE_ONLY"] = "false"
            })
            .Build());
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

        Assert.Contains("Create this project in the current organization (Acme)", cut.Markup);
        Assert.Contains("Organization name", cut.Markup);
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
        Assert.Contains("Organization name", cut.Markup);
    }

    [Fact]
    public async Task NewProject_ListsOnlyOrganizationsTheUserCanManageAndAllowsSelection()
    {
        var user = DbContext.Users.Single();
        var currentOrg = DbContext.Orgs.Single();
        var managedOrg = Org.Create("Second managed organization");
        var memberOrg = Org.Create("Member-only organization");
        DbContext.Orgs.AddRange(managedOrg, memberOrg);
        DbContext.OrgMembers.AddRange(
            OrgMember.Create(currentOrg.Id, user.Id, MemberRole.Owner),
            OrgMember.Create(managedOrg.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(memberOrg.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("Create this project in an organization you manage", cut.Markup);

        var selector = cut.FindComponent<MudBlazor.MudSelect<Guid?>>();
        var options = cut.FindComponents<MudBlazor.MudSelectItem<Guid?>>();
        var optionIds = options.Select(option => option.Instance.GetState(state => state.Value)).ToList();
        Assert.Contains((Guid?)currentOrg.Id, optionIds);
        Assert.Contains((Guid?)managedOrg.Id, optionIds);
        Assert.DoesNotContain((Guid?)memberOrg.Id, optionIds);

        await cut.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(managedOrg.Id));
        Assert.Equal((Guid?)managedOrg.Id, selector.Instance.GetState(state => state.Value));
    }

    [Fact]
    public async Task NewProject_SelectingCurrentOrganizationHidesNewOrganizationNameField()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Admin));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("Organization name", cut.Markup);
        var checkbox = cut.FindComponent<MudBlazor.MudCheckBox<bool>>();
        await cut.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(true));

        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.Contains("The project will be added to this organization.", cut.Markup);
    }
}
