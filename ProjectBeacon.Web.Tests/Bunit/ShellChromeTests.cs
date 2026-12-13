using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Infrastructure.Data;

namespace ProjectBeacon.Web.Tests.Bunit;

using Application.Persistence;

public sealed class ShellChromeTests : BUnitRenderBase
{
    public ShellChromeTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        Bunit.Services.AddSingleton<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
    }

    private IRenderedComponent<CascadingAuthenticationState> RenderAuthenticatedLayout() =>
        Bunit.RenderComponent<CascadingAuthenticationState>(parameters =>
            parameters.Add(component => component.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<Shared.MainLayout>(0);
                builder.CloseComponent();
            })));

    [Fact]
    public void MainLayout_HidesOrganizationNavigationFromProjectOnlyMembers()
    {
        var cut = RenderAuthenticatedLayout();

        Assert.DoesNotContain("href=\"/organization\"", cut.Markup);

        cut.Find(".beacon-mobile-more-trigger").Click();
        cut.WaitForAssertion(() =>
            Assert.DoesNotContain("href=\"/organization\"", cut.Markup));

        cut.Find(".beacon-command-trigger").Click();
        cut.WaitForAssertion(() =>
            Assert.DoesNotContain(cut.FindAll(".beacon-command-row"),
                row => row.TextContent.Contains("Organization", StringComparison.Ordinal)));
    }

    [Fact]
    public void MainLayout_ShowsOrganizationNavigationToOrganizationMembers()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(ProjectBeacon.Domain.Entities.Identity.OrgMember.Create(
            org.Id, user.Id, ProjectBeacon.Domain.Enums.MemberRole.Member));
        DbContext.SaveChanges();

        var project = DbContext.Projects.Single();
        var tenant = Bunit.Services.GetRequiredService<TenantContext>();
        tenant.Assign(project.Id, org.Id, unscoped: false);
        tenant.SetLifecycleStatus(org.LifecycleStatus, enforced: true);

        var cut = RenderAuthenticatedLayout();

        Assert.Contains("href=\"/organization\"", cut.Markup);
        Assert.DoesNotContain("href=\"/billing\"", cut.Markup);

        cut.Find(".beacon-mobile-more-trigger").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("href=\"/organization\"", cut.Markup);
            Assert.DoesNotContain("href=\"/billing\"", cut.Markup);
        });

        cut.Find(".beacon-command-trigger").Click();
        cut.WaitForAssertion(() =>
        {
            var rows = cut.FindAll(".beacon-command-row");
            Assert.Contains(rows, row =>
                row.TextContent.Contains("Organization", StringComparison.Ordinal));
            Assert.DoesNotContain(rows, row =>
                row.TextContent.Contains("Billing", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void MainLayout_ShowsBillingNavigationToOrganizationAdministrators()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        var project = DbContext.Projects.Single();
        DbContext.OrgMembers.Add(ProjectBeacon.Domain.Entities.Identity.OrgMember.Create(
            org.Id, user.Id, ProjectBeacon.Domain.Enums.MemberRole.Admin));
        DbContext.SaveChanges();

        var tenant = Bunit.Services.GetRequiredService<TenantContext>();
        tenant.Assign(project.Id, org.Id, unscoped: false);
        tenant.SetLifecycleStatus(org.LifecycleStatus, enforced: true);

        var cut = RenderAuthenticatedLayout();
        Assert.Contains("href=\"/billing\"", cut.Markup);

        cut.Find(".beacon-mobile-more-trigger").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains("href=\"/billing\"", cut.Markup));

        cut.Find(".beacon-command-trigger").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(cut.FindAll(".beacon-command-row"),
                row => row.TextContent.Contains("Billing", StringComparison.Ordinal)));
    }

    [Fact]
    public void MainLayout_RendersThemeAndFooterHierarchy()
    {
        var cut = RenderAuthenticatedLayout();
        var markup = cut.Markup;

        Assert.Contains("beacon-theme-dark", markup);
        var command = markup.IndexOf("beacon-command-trigger", StringComparison.Ordinal);
        var theme = markup.IndexOf("beacon-tool", StringComparison.Ordinal);
        var avatar = markup.IndexOf("beacon-avatar", StringComparison.Ordinal);
        Assert.True(command >= 0 && theme > command && avatar > theme);
        var fleet = markup.IndexOf("beacon-fleet", StringComparison.Ordinal);
        var prefs = markup.IndexOf("beacon-prefs", StringComparison.Ordinal);
        var version = markup.IndexOf("beacon-version", StringComparison.Ordinal);
        Assert.True(fleet >= 0 && prefs > fleet && version > prefs);
        Assert.DoesNotContain("Appearance", markup);

        var expectedGroups = new[]
        {
            "Workspace",
            "Project knowledge",
            "Delivery",
            "AI & Runtime",
            "Administration"
        };
        var desktopGroups = cut.FindAll(".beacon-nav-label")
            .Select(label => label.TextContent.Trim())
            .ToArray();
        Assert.Equal(expectedGroups, desktopGroups);

        // Mobile keeps the four frequent destinations pinned. More groups every
        // remaining destination with the same product IA, without duplicating those links.
        Assert.Contains("beacon-mobile-more-trigger", markup);
        Assert.Contains("href=\"/search\"", cut.Find(".beacon-nav").InnerHtml);
        Assert.Contains("href=\"/search\"", markup);
        Assert.Contains("href=\"/backlog\"", cut.Find(".beacon-nav").InnerHtml);
        Assert.Contains("href=\"/delivery\"", markup);
        Assert.Contains("href=\"/roadmap\"", markup);
        Assert.Contains("href=\"/decisions\"", markup);
        Assert.Contains("href=\"/reports\"", markup);
        Assert.Contains("href=\"/settings/connections\"", markup);

        cut.Find(".beacon-mobile-more-trigger").Click();
        cut.WaitForAssertion(() =>
        {
            var mobileGroups = cut.FindAll(".beacon-mobile-menu-label")
                .Select(label => label.TextContent.Trim())
                .ToArray();
            Assert.Equal(expectedGroups, mobileGroups);
            Assert.Contains("href=\"/context\"", cut.Markup);
            Assert.Contains("href=\"/settings/agents\"", cut.Markup);
            Assert.Contains("href=\"/project/settings\"", cut.Markup);
            Assert.Contains("href=\"/projects/new\"", cut.Markup);
        });

        cut.Find(".beacon-command-trigger").Click();
        cut.WaitForAssertion(() =>
        {
            var rows = cut.FindAll(".beacon-command-row");
            Assert.Contains(rows, row => row.TextContent.Contains("Project knowledge", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.TextContent.Contains("AI & Runtime", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.TextContent.Contains("Administration", StringComparison.Ordinal)
                && row.TextContent.Contains("Create project", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(rows, row => row.TextContent.Contains("Delivery", StringComparison.Ordinal)
                && row.TextContent.Contains("Reports", StringComparison.Ordinal));
        });

        Assert.Contains("Language", markup);
        Assert.Contains("Beacon v", markup);
    }
}
