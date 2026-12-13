using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ControlLayoutAuthorizationTests : BUnitRenderBase
{
    public ControlLayoutAuthorizationTests()
    {
        Bunit.Services.AddScoped<IAdminGate, DatabaseAdminGate>();
    }

    [Theory]
    [InlineData(OperatorRole.Support, true, false, true, false)]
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

        var cut = Bunit.RenderComponent<Shared.ControlLayout>();

        cut.WaitForAssertion(() =>
        {
            var links = cut.FindAll(".control-drawer a[href]")
                .Select(anchor => anchor.GetAttribute("href"))
                .ToHashSet(StringComparer.Ordinal);

            Assert.Contains("/admin/organizations", links);
            Assert.Contains("/admin/audit", links);
            Assert.Contains("/control/security", links);

            Assert.Equal(operations, links.Contains("/admin/operations"));
            Assert.Equal(billing, links.Contains("/admin/billing/plans"));
            Assert.Equal(billing, links.Contains("/admin/billing/invoices"));
            Assert.Equal(operatorManagement, links.Contains("/admin/operators"));
            Assert.Equal(emailSettings, links.Contains("/admin/email"));
        });
    }

    [Fact]
    public void ControlLayout_HidesOperatorDestinationsFromCustomerSession()
    {
        var cut = Bunit.RenderComponent<Shared.ControlLayout>();

        var links = cut.FindAll(".control-drawer a[href]")
            .Select(anchor => anchor.GetAttribute("href"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(links);
    }

    private void AuthenticateAs(OperatorRole role)
    {
        var user = DbContext.Users.Single();
        user.AssignOperatorRole(role.ToString());
        DbContext.SaveChanges();

        Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>()
            .TriggerAuthenticationStateChanged(
                "tester",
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
}
