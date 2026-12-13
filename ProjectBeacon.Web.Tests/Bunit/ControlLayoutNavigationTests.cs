using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ControlLayoutNavigationTests : BUnitRenderBase
{
    public ControlLayoutNavigationTests()
    {
        Bunit.Services.AddScoped<IAdminGate, DatabaseAdminGate>();
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());
    }

    [Theory]
    [InlineData(OperatorRole.Support, true, false, false, false)]
    [InlineData(OperatorRole.Billing, false, true, false, false)]
    [InlineData(OperatorRole.Auditor, true, true, false, false)]
    [InlineData(OperatorRole.SystemAdministrator, true, true, true, true)]
    public void ControlLayout_ShowsOnlyNavigationGrantedByPersistedRole(
        OperatorRole role,
        bool operations,
        bool billing,
        bool operatorManagement,
        bool emailSettings)
    {
        AuthenticateAs(role);
        using var cut = Bunit.RenderComponent<Shared.ControlLayout>();
        var links = Hrefs(cut);

        Assert.Contains("/admin/organizations", links);
        Assert.Contains("/admin/audit", links);
        Assert.Contains("/control/security", links);

        Assert.Equal(operations, links.Contains("/admin/operations"));
        Assert.Equal(billing, links.Contains("/admin/billing/plans"));
        Assert.Equal(billing, links.Contains("/admin/billing/invoices"));
        Assert.Equal(operatorManagement, links.Contains("/admin/operators"));
        Assert.Equal(emailSettings, links.Contains("/admin/email"));
    }

    [Theory]
    [InlineData(OperatorRole.Support)]
    [InlineData(OperatorRole.Billing)]
    [InlineData(OperatorRole.Auditor)]
    public void OperatorsPage_DeniesDirectNavigationToRolesWithoutManagementPermission(OperatorRole role)
    {
        AuthenticateAs(role);

        var cut = Bunit.RenderComponent<Features.Admin.Operators>();

        Assert.Contains(
            "Only an authorized SystemAdministrator can manage operator roles.",
            cut.Markup);
        Assert.Empty(cut.FindAll("table"));
        Assert.Empty(cut.FindAll("button"));
    }

    [Fact]
    public void OperatorsPage_AllowsDirectNavigationToSystemAdministrator()
    {
        AuthenticateAs(OperatorRole.SystemAdministrator);

        var cut = Bunit.RenderComponent<Features.Admin.Operators>();

        Assert.Contains("Assign least-privilege Control Plane roles", cut.Markup);
        Assert.NotEmpty(cut.FindAll("table"));
        Assert.NotEmpty(cut.FindAll("button"));
    }

    [Fact]
    public void BillingPlansPage_DeniesDirectNavigationToSupportOperator()
    {
        AuthenticateAs(OperatorRole.Support);

        var cut = Bunit.RenderComponent<Features.Admin.BillingPlans>();

        Assert.Contains("BillingRead permission is required to view the plan catalog.", cut.Markup);
        Assert.DoesNotContain("Product plans", cut.Markup);
        Assert.Empty(cut.FindAll("table"));
    }

    [Fact]
    public void BillingPlansPage_AllowsAuditorReadWithoutMutationControls()
    {
        AuthenticateAs(OperatorRole.Auditor);

        var cut = Bunit.RenderComponent<Features.Admin.BillingPlans>();

        Assert.Contains("Product plans", cut.Markup);
        Assert.DoesNotContain("New plan", cut.Markup);
        Assert.DoesNotContain(">Edit<", cut.Markup);
    }

    [Fact]
    public void EmailPage_DeniesDirectNavigationToAuditor()
    {
        AuthenticateAs(OperatorRole.Auditor);

        var cut = Bunit.RenderComponent<Features.Admin.Email>();

        Assert.Contains("You do not have permission to view platform email settings.", cut.Markup);
        // The page header explains the feature even on the denied state; no
        // settings fields, delivery history or actions may be rendered.
        Assert.DoesNotContain("SMTP host", cut.Markup);
        Assert.DoesNotContain("Recent delivery attempts", cut.Markup);
        Assert.Empty(cut.FindAll("input"));
        Assert.Empty(cut.FindAll("button"));
    }

    [Fact]
    public void ControlLayout_HidesOperatorDestinationsFromCustomerSession()
    {
        using var cut = Bunit.RenderComponent<Shared.ControlLayout>();

        Assert.Empty(Hrefs(cut));
    }

    private void AuthenticateAs(OperatorRole role)
    {
        var user = DbContext.Users.Single();
        user.AssignOperatorRole(role.ToString());
        DbContext.SaveChanges();

        Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>()
            .TriggerAuthenticationStateChanged(
                "operator-test",
                Array.Empty<string>(),
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                    // The isolated Control Plane ticket marks every admitted operator;
                    // DatabaseAdminGate resolves the persisted least-privilege role.
                    new Claim("isAdmin", "true"),
                    new Claim("control_plane", "true")
                },
                "ControlCookie");
    }

    private static HashSet<string?> Hrefs(IRenderedComponent<Shared.ControlLayout> cut) =>
        cut.FindAll(".control-drawer a[href]")
            .Select(anchor => anchor.GetAttribute("href"))
            .ToHashSet(StringComparer.Ordinal);
}
