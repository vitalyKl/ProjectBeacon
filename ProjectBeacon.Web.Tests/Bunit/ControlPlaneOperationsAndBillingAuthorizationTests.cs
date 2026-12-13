using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Operations;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ControlPlaneOperationsAndBillingAuthorizationTests : BUnitRenderBase
{
    private readonly TrackingPlatformOperationsService _operations = new();
    private readonly TrackingContainerLogClient _containerLogs = new();

    public ControlPlaneOperationsAndBillingAuthorizationTests()
    {
        Bunit.Services.AddScoped<IAdminGate, DatabaseAdminGate>();
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());
        Bunit.Services.AddSingleton<IPlatformOperationsService>(_operations);
        Bunit.Services.AddSingleton<IPlatformContainerLogClient>(_containerLogs);
    }

    [Fact]
    public void OperationsPage_DeniesDirectAccessToBillingRoleBeforeReadingHeartbeatData()
    {
        AuthenticateAs(OperatorRole.Billing);

        var cut = Bunit.RenderComponent<Features.Admin.Operations>();

        Assert.Contains(
            "OperationsRead permission is required for the operations overview.",
            cut.Markup);
        Assert.DoesNotContain("Service instances", cut.Markup);
        Assert.DoesNotContain("Restricted container logs", cut.Markup);
        Assert.Equal(0, _operations.SnapshotCalls);
        Assert.Equal(0, _containerLogs.CallCount);
    }

    [Fact]
    public void OperationsPage_AllowsAuditorReadButDoesNotExposeRestrictedContainerLogs()
    {
        AuthenticateAs(OperatorRole.Auditor);

        var cut = Bunit.RenderComponent<Features.Admin.Operations>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Service instances", cut.Markup);
            Assert.Contains("control-web-instance", cut.Markup);
            Assert.DoesNotContain("Restricted container logs", cut.Markup);
            Assert.Equal(1, _operations.SnapshotCalls);
            Assert.Equal(0, _containerLogs.CallCount);
        });
    }

    [Fact]
    public void BillingInvoicesPage_DeniesDirectAccessToSupportRoleBeforeRenderingInvoiceData()
    {
        AuthenticateAs(OperatorRole.Support);

        var cut = Bunit.RenderComponent<Features.Admin.BillingInvoices>();

        Assert.Contains("BillingRead permission is required to view invoices.", cut.Markup);
        Assert.Empty(cut.FindAll("table"));
        Assert.Empty(cut.FindAll("input"));
        Assert.DoesNotContain("Issue invoice", cut.Markup);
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
                    new System.Security.Claims.Claim(
                        System.Security.Claims.ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                    new System.Security.Claims.Claim("isAdmin", "true"),
                    new System.Security.Claims.Claim("control_plane", "true")
                },
                "ControlCookie");
    }

    private sealed class TrackingPlatformOperationsService : IPlatformOperationsService
    {
        public int SnapshotCalls { get; private set; }

        public Task RecordHeartbeatAsync(
            PlatformServiceHeartbeatWrite heartbeat,
            CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<PlatformOperationsSnapshot> GetSnapshotAsync(
            AdminActor actor,
            CancellationToken ct = default)
        {
            SnapshotCalls++;
            var observedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new PlatformOperationsSnapshot(
                observedAt,
                [
                    new PlatformServiceInstance(
                        PlatformServiceKind.Web,
                        "control-web-instance",
                        "0.7.6.1",
                        "Testing",
                        observedAt.AddHours(-1),
                        observedAt,
                        PlatformServiceHealth.Healthy,
                        IsStale: false)
                ]));
        }
    }

    private sealed class TrackingContainerLogClient : IPlatformContainerLogClient
    {
        public int CallCount { get; private set; }

        public Task<Result<PlatformContainerLogResponse>> GetLogsAsync(
            AdminActor actor,
            PlatformLogTarget service,
            int tail = 200,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(Result.Ok(new PlatformContainerLogResponse(
                service,
                "test-container",
                DateTimeOffset.UtcNow,
                0,
                [])));
        }
    }
}
