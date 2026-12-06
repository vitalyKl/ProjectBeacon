using Bunit;
using MudBlazor;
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
    public void OrganizationOwner_CanChooseAnExistingManagedOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("managed-organization-select", cut.Markup);
        Assert.Contains("Acme", cut.Markup);
        Assert.DoesNotContain("Create a new organization", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.DoesNotContain("Organizations are provisioned by the ProjectBeacon platform operator", cut.Markup);
        Assert.False(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));
    }

    [Fact]
    public void OrganizationMemberWithoutAdminRights_CannotChooseAnOrganizationOrCreateOne()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.DoesNotContain("managed-organization-select", cut.Markup);
        Assert.Contains("Organizations are provisioned by the ProjectBeacon platform operator", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.True(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task InviteOnlyPickerIncludesEveryManagedOrganizationButNoMemberOnlyOrganization()
    {
        var user = DbContext.Users.Single();
        var current = DbContext.Orgs.Single();
        var secondManaged = Org.Create("Bravo managed");
        var memberOnly = Org.Create("Charlie member");
        DbContext.Orgs.AddRange(secondManaged, memberOnly);
        DbContext.OrgMembers.AddRange(
            OrgMember.Create(current.Id, user.Id, MemberRole.Owner),
            OrgMember.Create(secondManaged.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(memberOnly.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("managed-organization-select", cut.Markup);
        var organizationSelect = cut.FindComponent<MudSelect<Guid?>>();
        var options = cut.FindComponents<MudSelectItem<Guid?>>()
            .Select(option => option.Instance.Value)
            .ToHashSet();
        Assert.Contains(current.Id, options);
        Assert.Contains(secondManaged.Id, options);
        Assert.DoesNotContain(memberOnly.Id, options);
        Assert.DoesNotContain("Create a new organization", cut.Markup);

        await cut.InvokeAsync(() => organizationSelect.Instance.ValueChanged.InvokeAsync(secondManaged.Id));
        await cut.WaitForAssertion(() => Assert.Contains("Bravo managed", cut.Markup));
    }
}
