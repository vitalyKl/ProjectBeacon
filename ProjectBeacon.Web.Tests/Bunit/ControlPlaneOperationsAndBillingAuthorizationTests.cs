using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Operations;
using ProjectBeacon.Application.Organizations;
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
        Bunit.Services.AddSingleton<IOrganizationAdminService, UnusedOrganizationAdminService>();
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
    public void OperationsPage_ClearsHeartbeatAndLogDataWhenOperationsReadIsRevoked()
    {
        AuthenticateAs(OperatorRole.Support);

        var cut = Bunit.RenderComponent<Features.Admin.Operations>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("control-web-instance", cut.Markup);
            Assert.Contains("Restricted container logs", cut.Markup);
        });

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Load logs", StringComparison.Ordinal))
            .Click();
        cut.WaitForAssertion(() => Assert.Equal(1, _containerLogs.CallCount));

        var user = DbContext.Users.Single();
        user.AssignOperatorRole(OperatorRole.Billing.ToString());
        DbContext.SaveChanges();

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Refresh", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("OperationsRead permission is required for the operations overview.", cut.Markup);
            Assert.DoesNotContain("control-web-instance", cut.Markup);
            Assert.DoesNotContain("Restricted container logs", cut.Markup);
            Assert.DoesNotContain("No recent log output", cut.Markup);
        });
    }

    [Fact]
    public void OperationsPage_RechecksContainerLogPermissionAfterRoleRevocation()
    {
        AuthenticateAs(OperatorRole.Support);

        var cut = Bunit.RenderComponent<Features.Admin.Operations>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Restricted container logs", cut.Markup);
            Assert.Equal(1, _operations.SnapshotCalls);
        });

        var user = DbContext.Users.Single();
        user.AssignOperatorRole(OperatorRole.Auditor.ToString());
        DbContext.SaveChanges();

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Load logs", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("Restricted container logs", cut.Markup);
            Assert.Contains("ContainerLogsRead permission is no longer available.", cut.Markup);
            Assert.Equal(0, _containerLogs.CallCount);
        });
    }

    [Fact]
    public void SecurityPage_DeniesRevokedOperatorBeforeTreatingItAsExpiredTOTPUnlock()
    {
        AuthenticateAs(OperatorRole.SystemAdministrator);

        var user = DbContext.Users.Single();
        user.BeginTotp("test-totp-cipher");
        user.ConfirmTotp();
        user.SetTotpRecoveryCodeHashes(
            Enumerable.Range(1, 10).Select(value => value.ToString("x64")));
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Admin.Security>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Authenticator enabled", cut.Markup);
            Assert.Contains("Replace recovery codes", cut.Markup);
        });

        // An active role without a recent step-up must remain on the read-only page.
        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Replace recovery codes", StringComparison.Ordinal))
            .Click();
        cut.WaitForAssertion(() => Assert.Contains("Authenticator enabled", cut.Markup));

        user.RemoveOperatorRole();
        DbContext.SaveChanges();

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Replace recovery codes", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("You do not have permission to manage operator security.", cut.Markup);
            Assert.DoesNotContain("Authenticator enabled", cut.Markup);
            Assert.DoesNotContain("Replace recovery codes", cut.Markup);
            Assert.DoesNotContain("Unlock the Control Plane for ten minutes", cut.Markup);
        });
    }

    [Fact]
    public void EmailPage_ClearsSmtpSettingsAndDeliveryHistoryWhenReadPermissionIsRevoked()
    {
        AuthenticateAs(OperatorRole.SystemAdministrator);

        var cut = Bunit.RenderComponent<Features.Admin.Email>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("SMTP configuration", cut.Markup);
            Assert.Contains("Recent delivery attempts", cut.Markup);
        });

        var user = DbContext.Users.Single();
        user.AssignOperatorRole(OperatorRole.Support.ToString());
        DbContext.SaveChanges();

        cut.FindAll("button")
            .Single(button => string.Equals(button.TextContent.Trim(), "Reload", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("You do not have permission to view platform email settings.", cut.Markup);
            Assert.Contains("Platform-wide SMTP configuration", cut.Markup);
            Assert.DoesNotContain("SMTP host", cut.Markup);
            Assert.DoesNotContain("Recent delivery attempts", cut.Markup);
            Assert.Empty(cut.FindAll("input"));
            Assert.Empty(cut.FindAll("button"));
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

    private sealed class UnusedOrganizationAdminService : IOrganizationAdminService
    {
        public Task<Result<OrganizationAdminPage>> ListAsync(
            AdminActor actor, string? search = null, int page = 1, int pageSize = 25,
            CancellationToken ct = default) => throw new InvalidOperationException("Denied route must not read organizations.");

        public Task<Result<OrganizationAdminDetails>> GetAsync(
            AdminActor actor, Guid orgId, CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not read organizations.");

        public Task<Result<OperatorInviteCreated>> CreateAsync(
            AdminActor actor, CreateOrganizationWithOwnerRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not create invitations.");

        public Task<Result<OperatorInviteCreated>> InviteOwnerAsync(
            AdminActor actor, Guid orgId, string email, CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not create invitations.");

        public Task<Result> RevokeInviteAsync(
            AdminActor actor, Guid orgId, Guid inviteId, CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not change invitations.");

        public Task<Result> ChangeMemberRoleAsync(
            AdminActor actor, Guid orgId, Guid userId, MemberRole role, CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not change organization members.");

        public Task<Result> SetAccountDisabledAsync(
            AdminActor actor, Guid orgId, Guid userId, bool disabled, CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not change account lifecycle.");

        public Task<Result> SetLifecycleStatusAsync(
            AdminActor actor, Guid orgId, OrganizationLifecycleStatus target, string reason,
            CancellationToken ct = default) =>
            throw new InvalidOperationException("Denied route must not change organization lifecycle.");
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
