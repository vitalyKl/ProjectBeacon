namespace ProjectBeacon.Web.Tests.Bunit;

using System.Security.Claims;
using Application.Admin;
using Application.Audit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Enums;

public sealed class ControlPlaneAuditAuthorizationTests : BUnitRenderBase
{
    private readonly TrackingAuditReader _reader = new();

    public ControlPlaneAuditAuthorizationTests()
    {
        Bunit.Services.AddScoped<IAdminGate, DatabaseAdminGate>();
        Bunit.Services.AddSingleton<IAuditReader>(_reader);
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());
    }

    [Fact]
    public void AuditPage_RechecksPersistedOperatorRoleBeforeEveryRead()
    {
        var user = DbContext.Users.Single();
        user.AssignOperatorRole(nameof(OperatorRole.SystemAdministrator));
        DbContext.SaveChanges();

        var auth = Bunit.Services.GetRequiredService<Bunit.TestDoubles.FakeAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim("isAdmin", "true"),
                new Claim("control_plane", "true")
            },
            "ControlCookie");

        var cut = Bunit.RenderComponent<Features.Admin.Audit>();

        Assert.Equal(1, _reader.CallCount);
        Assert.Contains("AuditTotal", cut.Markup);

        // A different SystemAdministrator revokes this account's operator role while
        // the page's Blazor circuit remains open. The next filter read must not reuse
        // the AdminActor captured during initial page load.
        user.RemoveOperatorRole();
        DbContext.SaveChanges();

        var applyFilters = cut.FindAll("button")
            .First(button => button.TextContent.Contains("AuditApplyFilters", StringComparison.Ordinal));
        applyFilters.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(1, _reader.CallCount);
            Assert.Contains("AuditAccessDenied", cut.Markup);
            Assert.DoesNotContain("AuditTotal", cut.Markup);
        });
    }

    private sealed class TrackingAuditReader : IAuditReader
    {
        public int CallCount { get; private set; }

        public Task<AuditPage> ListAsync(
            AdminActor actor,
            AuditQuery query,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(new AuditPage([], 0, query.Page, query.PageSize));
        }
    }
}
