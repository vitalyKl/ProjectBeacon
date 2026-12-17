using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Entities.Agents;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// The readiness diagnostic surface (notifications contract §6/§9 step 5/§10.6): the page
/// lists the caller's own sanitized targets, and a run happens only through the explicit
/// opt-in confirmation that names what will be contacted and records the consent version.
/// </summary>
public sealed class ReadinessRenderTests : BUnitRenderBase
{
    private Guid AuthenticateAsProjectOwner()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", org.Id.ToString("D"))
            },
            "TestAuth");

        return user.Id;
    }

    [Fact]
    public void Readiness_PageRunsCheckOnlyThroughTheOptInConfirmation()
    {
        var userId = AuthenticateAsProjectOwner();
        DbContext.AgentProviderConnections.Add(
            AgentProviderConnection.Create(userId, "openai", string.Empty, null, null));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Readiness.Readiness>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Provider connection openai", cut.Markup);
            Assert.Contains("NotConfigured", cut.Markup);
            Assert.Contains("Configuration is incomplete.", cut.Markup);
            Assert.Contains("href=\"/settings/connections\"", cut.Markup);
        }, TimeSpan.FromSeconds(10));

        cut.Find("[data-testid='readiness-run-check']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Run the readiness check for provider", cut.Markup);
            Assert.Contains("readiness-optin-v1", cut.Markup);
        }, TimeSpan.FromSeconds(10));

        cut.Find("[data-testid='readiness-confirm-run']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Tested at", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Readiness_PageCancelHidesTheConsentPanel()
    {
        var userId = AuthenticateAsProjectOwner();
        DbContext.AgentProviderConnections.Add(
            AgentProviderConnection.Create(userId, "openai", string.Empty, null, null));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Readiness.Readiness>();

        cut.WaitForAssertion(() =>
        {
            Assert.NotEmpty(cut.FindAll("[data-testid='readiness-run-check']"));
        }, TimeSpan.FromSeconds(10));

        cut.Find("[data-testid='readiness-run-check']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("readiness-optin-v1", cut.Markup);
        }, TimeSpan.FromSeconds(10));

        cut.Find("[data-testid='readiness-cancel-confirm']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("readiness-optin-v1", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }
}