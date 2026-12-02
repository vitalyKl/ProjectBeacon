namespace ProjectBeacon.Web.Tests;

using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ProjectBeacon.Infrastructure;

public sealed class ControlPlaneAuthenticationHttpTests
{
    [Fact]
    public async Task ProcessLiveness_DoesNotDependOnDatabaseReadiness()
    {
        await using var factory = new ControlPlaneWebTestFactory();
        var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/health/live", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("live", payload.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Bootstrap_RejectsSecondInitializationWithConflict()
    {
        await using var factory = new ControlPlaneWebTestFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        await BootstrapOnControlHostAsync(client);

        using var request = Request(HttpMethod.Post, "/v1/auth/bootstrap", "control.localhost");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WebTestFactory.BootstrapToken);
        request.Content = JsonContent.Create(new { });
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public void ControlPlaneRazorRoutes_UseDefaultSchemeCompatibleAuthorizationMetadata()
    {
        // Blazor's AuthorizeRouteView rejects component [Authorize] metadata that pins
        // AuthenticationSchemes. The smart default scheme selects ControlCookie from
        // the control host, so the component metadata must leave this property unset.
        var controlPlanePages = new[]
        {
            typeof(ProjectBeacon.Web.Features.Admin.Audit),
            typeof(ProjectBeacon.Web.Features.Admin.BillingInvoices),
            typeof(ProjectBeacon.Web.Features.Admin.BillingPlans),
            typeof(ProjectBeacon.Web.Features.Admin.Email),
            typeof(ProjectBeacon.Web.Features.Admin.Operations),
            typeof(ProjectBeacon.Web.Features.Admin.Operators),
            typeof(ProjectBeacon.Web.Features.Admin.Organizations),
            typeof(ProjectBeacon.Web.Features.Admin.Security)
        };

        foreach (var pageType in controlPlanePages)
        {
            var authorize = Assert.Single(
                pageType.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
            Assert.True(
                string.IsNullOrWhiteSpace(authorize.AuthenticationSchemes),
                $"{pageType.FullName} must use the host-selected default authentication scheme.");
        }
    }

    [Fact]
    public async Task ControlCookie_AuthenticatesAuditApi_ButCustomerCookieDoesNot()
    {
        await using var factory = new ControlPlaneWebTestFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var password = await BootstrapOnControlHostAsync(client);

        // A normal customer login issues BeaconAuth on the customer host.
        using var customerLogin = Request(HttpMethod.Post, "/v1/auth/cookie-login", "app.projectbeacon.tech");
        customerLogin.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["login"] = "admin",
            ["password"] = password
        });
        var customerLoginResponse = await client.SendAsync(customerLogin, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, customerLoginResponse.StatusCode);
        var customerCookie = GetCookie(customerLoginResponse, "BeaconAuth");
        Assert.NotNull(customerCookie);

        // The customer cookie is not accepted by the Control Plane authentication selector.
        using var customerCookieAudit = Request(HttpMethod.Get, "/v1/admin/audit", "control.localhost");
        customerCookieAudit.Headers.TryAddWithoutValidation("Cookie", customerCookie);
        var customerCookieResponse = await client.SendAsync(customerCookieAudit, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, customerCookieResponse.StatusCode);

        // A customer JWT must not be promoted to an operator session either.
        using var jwtLogin = Request(HttpMethod.Post, "/v1/auth/login", "app.projectbeacon.tech");
        jwtLogin.Content = JsonContent.Create(new { Login = "admin", Password = password });
        var jwtLoginResponse = await client.SendAsync(jwtLogin, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, jwtLoginResponse.StatusCode);
        var loginJson = await jwtLoginResponse.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        var customerJwt = loginJson.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(customerJwt));

        using var customerJwtAudit = Request(HttpMethod.Get, "/v1/admin/audit", "control.localhost");
        customerJwtAudit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerJwt);
        var customerJwtResponse = await client.SendAsync(customerJwtAudit, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, customerJwtResponse.StatusCode);

        // A separate Control Plane login issues BeaconControlAuth.
        using var controlLogin = Request(HttpMethod.Post, "/v1/auth/control-cookie-login", "control.localhost");
        controlLogin.Headers.TryAddWithoutValidation("Origin", "http://control.localhost");
        controlLogin.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        controlLogin.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["login"] = "admin",
            ["password"] = password
        });
        var controlLoginResponse = await client.SendAsync(controlLogin, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, controlLoginResponse.StatusCode);
        Assert.Equal("/admin/audit", controlLoginResponse.Headers.Location?.ToString());
        var controlCookie = GetCookie(controlLoginResponse, "BeaconControlAuth");
        Assert.NotNull(controlCookie);
        var setCookie = controlLoginResponse.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("BeaconControlAuth=", StringComparison.Ordinal));
        Assert.Contains("Secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SameSite=Strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Domain=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.False(HasCookie(controlLoginResponse, "BeaconAuth"));

        using var controlCookieAudit = Request(HttpMethod.Get, "/v1/admin/audit", "control.localhost");
        controlCookieAudit.Headers.TryAddWithoutValidation("Cookie", controlCookie);
        var controlCookieResponse = await client.SendAsync(controlCookieAudit, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, controlCookieResponse.StatusCode);
        var page = await controlCookieResponse.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(page.GetProperty("items").ValueKind == JsonValueKind.Array);

        // A valid operator cookie without enrolled TOTP cannot unlock sensitive actions.
        using var elevation = Request(HttpMethod.Post, "/control/elevate", "control.localhost");
        elevation.Headers.TryAddWithoutValidation("Origin", "http://control.localhost");
        elevation.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        elevation.Headers.TryAddWithoutValidation("Cookie", controlCookie);
        elevation.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "123456"
        });
        var elevationResponse = await client.SendAsync(elevation, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, elevationResponse.StatusCode);
        Assert.Equal("/control/security?mfa=required", elevationResponse.Headers.Location?.ToString());
    }

    [Fact]
    public async Task CustomerHost_CannotUseControlLoginOrReachAuditApi()
    {
        await using var factory = new ControlPlaneWebTestFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var password = await BootstrapOnControlHostAsync(client);

        using var controlLoginOnCustomerHost = Request(
            HttpMethod.Post, "/v1/auth/control-cookie-login", "app.projectbeacon.tech");
        controlLoginOnCustomerHost.Headers.TryAddWithoutValidation("Origin", "http://app.projectbeacon.tech");
        controlLoginOnCustomerHost.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        controlLoginOnCustomerHost.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["login"] = "admin",
            ["password"] = password
        });
        var loginResponse = await client.SendAsync(
            controlLoginOnCustomerHost, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, loginResponse.StatusCode);
        Assert.False(HasCookie(loginResponse, "BeaconControlAuth"));

        using var auditOnCustomerHost = Request(
            HttpMethod.Get, "/v1/admin/audit", "app.projectbeacon.tech");
        var auditResponse = await client.SendAsync(
            auditOnCustomerHost, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, auditResponse.StatusCode);
    }

    [Fact]
    public async Task ControlLogin_RejectsSiblingSubdomainOrigin()
    {
        await using var factory = new ControlPlaneWebTestFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var password = await BootstrapOnControlHostAsync(client);
        using var request = Request(
            HttpMethod.Post, "/v1/auth/control-cookie-login", "control.localhost");
        request.Headers.TryAddWithoutValidation("Origin", "http://app.localhost");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["login"] = "admin",
            ["password"] = password
        });

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(HasCookie(response, "BeaconControlAuth"));
    }

    [Fact]
    public async Task ControlLogout_ClearsOnlyOperatorCookieAndLeavesCustomerSessionValid()
    {
        await using var factory = new ControlPlaneWebTestFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        var password = await BootstrapOnControlHostAsync(client);

        using var customerLogin = Request(
            HttpMethod.Post, "/v1/auth/cookie-login", "app.projectbeacon.tech");
        customerLogin.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["login"] = "admin",
            ["password"] = password
        });
        using var customerLoginResponse = await client.SendAsync(
            customerLogin, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, customerLoginResponse.StatusCode);
        var customerCookie = GetCookie(customerLoginResponse, "BeaconAuth");
        Assert.NotNull(customerCookie);

        using var controlLogin = Request(
            HttpMethod.Post, "/v1/auth/control-cookie-login", "control.localhost");
        controlLogin.Headers.TryAddWithoutValidation("Origin", "http://control.localhost");
        controlLogin.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        controlLogin.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["login"] = "admin",
            ["password"] = password
        });
        using var controlLoginResponse = await client.SendAsync(
            controlLogin, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, controlLoginResponse.StatusCode);
        var controlCookie = GetCookie(controlLoginResponse, "BeaconControlAuth");
        Assert.NotNull(controlCookie);

        using var logout = Request(HttpMethod.Post, "/control/logout", "control.localhost");
        logout.Headers.TryAddWithoutValidation("Origin", "http://control.localhost");
        logout.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        logout.Headers.TryAddWithoutValidation("Cookie", controlCookie);
        logout.Content = new FormUrlEncodedContent(new Dictionary<string, string>());
        using var logoutResponse = await client.SendAsync(
            logout, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, logoutResponse.StatusCode);
        Assert.Equal("/control/login", logoutResponse.Headers.Location?.ToString());
        var clearedControlCookie = logoutResponse.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("BeaconControlAuth=", StringComparison.Ordinal));
        Assert.Contains("expires=", clearedControlCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BeaconAuth=", string.Join("\n", logoutResponse.Headers.GetValues("Set-Cookie")));

        // Operator logout is scoped to its own host-only cookie and must not revoke
        // or clear the separately issued customer session.
        using var customerMe = Request(HttpMethod.Get, "/v1/auth/me", "app.projectbeacon.tech");
        customerMe.Headers.TryAddWithoutValidation("Cookie", customerCookie);
        using var customerResponse = await client.SendAsync(
            customerMe, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, customerResponse.StatusCode);
    }

    private static async Task<string> BootstrapOnControlHostAsync(HttpClient client)
    {
        using var request = Request(HttpMethod.Post, "/v1/auth/bootstrap", "control.localhost");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", WebTestFactory.BootstrapToken);
        request.Content = JsonContent.Create(new { });

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(
            cancellationToken: TestContext.Current.CancellationToken);
        return json.GetProperty("password").GetString()!;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string host)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Host = host;
        return request;
    }

    private static string? GetCookie(HttpResponseMessage response, string name)
    {
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(value => value.StartsWith(name + "=", StringComparison.Ordinal))
            : null;
        return cookie?.Split(';', 2)[0];
    }

    private static bool HasCookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
        && values.Any(value => value.StartsWith(name + "=", StringComparison.Ordinal));
}

public sealed class ControlPlaneWebTestFactory : WebTestFactory
{
    public ControlPlaneWebTestFactory()
    {
        Environment.SetEnvironmentVariable("BEACON_MIGRATE_ON_START", "false");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseEnvironment("Production");
        builder.UseSetting("Control:Host", "control.localhost");
        builder.ConfigureServices(services =>
        {
            // This factory uses one externally-owned in-memory SQLite connection.
            // A periodic background heartbeat can still be unwinding a scoped DbContext
            // while WebApplicationFactory tears down that connection. Heartbeat persistence
            // is covered by the PostgreSQL migration integration test instead.
            var heartbeat = services.FirstOrDefault(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(PlatformHeartbeatHostedService));
            if (heartbeat is not null)
                services.Remove(heartbeat);
        });
    }
}
