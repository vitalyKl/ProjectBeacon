using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Admin;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-16 (Admin/Operators.razor): a role-change click denied by the AdminGate — for
/// example a SystemAdministrator without a current TOTP unlock — must surface a visible
/// warning through the Notifications snackbar (GetOperatorAsync reports the denial) instead
/// of returning silently, and the destructive confirmation dialog must not open.
/// </summary>
public sealed class OperatorRoleDenialFeedbackTests : BUnitRenderBase
{
    public OperatorRoleDenialFeedbackTests()
    {
        // ControlLayout pages verify the Control Plane host before loading data.
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());
    }

    [Fact]
    public void Operators_RemoveRoleWithoutTotpElevation_ShowsWarningAndOpensNoDialog()
    {
        var user = DbContext.Users.Single();
        user.AssignOperatorRole(OperatorRole.SystemAdministrator.ToString());
        DbContext.SaveChanges();

        Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>()
            .TriggerAuthenticationStateChanged(
                "operator-test",
                Array.Empty<string>(),
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                    new Claim("isAdmin", "true"),
                    new Claim("control_plane", "true")
                },
                "ControlCookie");

        var cut = Bunit.Render<OperatorsControlTestHost>();

        // The page-level admin check passes (IsAdmin claim + SystemAdministrator account),
        // so the operator table loads and the Remove action becomes clickable.
        cut.WaitForAssertion(
            () => Assert.Contains(user.Login, cut.Markup, StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));

        cut.FindAll("button")
            .Single(button => button.TextContent.Trim() == "Remove")
            .Click();

        cut.WaitForAssertion(() =>
        {
            // The denial is reported as a warning snackbar, not swallowed.
            Assert.Contains(
                "Operator role changes require a current TOTP unlock.",
                cut.Markup,
                StringComparison.Ordinal);
            // The denial happens before the destructive action: no confirmation dialog.
            Assert.DoesNotContain(
                "Remove this operator role? The account's existing sessions will be invalidated.",
                cut.Markup,
                StringComparison.Ordinal);
        });
    }
}