using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using MudBlazor;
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
    public void NewProject_OrganizationOwnerCanChooseManagedOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.Contains("managed-organization-select", cut.Markup);
        Assert.Contains("Acme", cut.Markup);
        Assert.Contains("Create a new organization", cut.Markup);
        Assert.DoesNotContain("Organization name", cut.Markup);
        Assert.False(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));
    }

    [Fact]
    public void NewProject_OrganizationMemberCannotChooseManagedOrganization()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Member));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        Assert.DoesNotContain("managed-organization-select", cut.Markup);
        Assert.DoesNotContain("Acme", cut.Markup);
        Assert.Contains("Organization name", cut.Markup);
    }

    [Fact]
    public async Task NewProject_ListsOnlyActiveOrganizationsWhereTheUserIsOwnerOrAdmin()
    {
        var user = DbContext.Users.Single();
        var current = DbContext.Orgs.Single();
        var managed = Org.Create("Bravo managed");
        var memberOnly = Org.Create("Charlie member");
        var suspended = Org.Create("Delta suspended");
        suspended.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);

        DbContext.Orgs.AddRange(managed, memberOnly, suspended);
        DbContext.OrgMembers.AddRange(
            OrgMember.Create(current.Id, user.Id, MemberRole.Owner),
            OrgMember.Create(managed.Id, user.Id, MemberRole.Admin),
            OrgMember.Create(memberOnly.Id, user.Id, MemberRole.Member),
            OrgMember.Create(suspended.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Projects.New>();

        var organizationSelect = cut.FindComponent<MudSelect<Guid?>>();
        var options = cut.FindComponents<MudSelectItem<Guid?>>()
            .Select(option => option.Instance.Value)
            .ToHashSet();
        Assert.Contains(current.Id, options);
        Assert.Contains(managed.Id, options);
        Assert.DoesNotContain(memberOnly.Id, options);
        Assert.DoesNotContain(suspended.Id, options);

        await cut.InvokeAsync(() => organizationSelect.Instance.ValueChanged.InvokeAsync(managed.Id));
        await cut.WaitForAssertion(() => Assert.Contains("Bravo managed", cut.Markup));
    }
}
