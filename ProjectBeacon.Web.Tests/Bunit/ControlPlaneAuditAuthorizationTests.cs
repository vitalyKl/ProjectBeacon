using System.Security.Claims;
using global::Bunit;
using global::Bunit.TestDoubles;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Application.Audit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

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

        var auth = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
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

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(1, _reader.CallCount);
            Assert.NotEmpty(cut.FindAll("table"));
        });

        // A different SystemAdministrator revokes this account's operator role while
        // the page's Blazor circuit remains open. The next filter read must not reuse
        // the AdminActor captured during initial page load.
        user.RemoveOperatorRole();
        DbContext.SaveChanges();

        cut.Find("[data-testid='audit-apply-filters']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(1, _reader.CallCount);
            Assert.Single(cut.FindAll("[data-testid='audit-access-denied']"));
            Assert.Empty(cut.FindAll("table"));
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
            var entry = new AuditEntry(
                Guid.NewGuid(),
                DateTime.UtcNow,
                ProjectBeacon.Domain.Entities.Audit.AuditActorKind.Human,
                actor.UserId,
                null,
                null,
                "platform.operator_role.assigned",
                "User",
                actor.UserId.ToString("D"),
                null,
                null,
                ProjectBeacon.Domain.Entities.Audit.AuditOutcome.Success,
                null,
                null,
                null,
                null);
            return Task.FromResult(new AuditPage([entry], 1, query.Page, query.PageSize));
        }
    }
}
