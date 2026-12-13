namespace ProjectBeacon.API.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Application.Auth;
using Infrastructure.Data;
using ProjectBeacon.Application.Entitlements;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Application.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

[Collection("api-http")]
public sealed class AuthHttpTests
{
    [Fact]
    public async Task Login_WrongPassword_Unauthorized()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var bootstrap = await client.SendAsync(BootstrapRequest(AuthApiFactory.BootstrapToken), cancellationToken: TestContext.Current.CancellationToken);
        bootstrap.EnsureSuccessStatusCode();

        var fail = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "admin", Password = "nope" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, fail.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_ParallelRequests_CreateExactlyOneAdminAndAuditTheRest()
    {
        await using var factory = new AuthApiFactory();
        using var client = factory.CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var request = BootstrapRequest(AuthApiFactory.BootstrapToken);
            return await client.SendAsync(request, cancellationToken: TestContext.Current.CancellationToken);
        }));

        try
        {
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
            Assert.Equal(3, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));

            // The one-time transition remains closed after the concurrent winner commits.
            using var secondRequest = BootstrapRequest(AuthApiFactory.BootstrapToken);
            using var secondResponse = await client.SendAsync(
                secondRequest, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        using (TenantScope.EnterUnscoped())
        {
            Assert.Equal(1, await db.Users.CountAsync(user => user.IsAdmin, TestContext.Current.CancellationToken));
            Assert.Equal(1, await db.AuditEvents.CountAsync(
                item => item.Action == "platform.bootstrap.completed", TestContext.Current.CancellationToken));
            Assert.Equal(4, await db.AuditEvents.CountAsync(
                item => item.Action == "platform.bootstrap.denied", TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task AuthEndpoints_RateLimited()
    {
        Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", "5");
        Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", "60");
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();

        HttpResponseMessage? last = null;
        for (var i = 0; i < 6; i++)
            last = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "nobody", Password = "x" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, last!.StatusCode);
    }

    [Fact]
    public async Task BootstrapEndpoint_RateLimited()
    {
        var previousLimit = Environment.GetEnvironmentVariable("RATE_LIMIT_PER_WINDOW");
        var previousWindow = Environment.GetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS");
        Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", "5");
        Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", "60");
        try
        {
            await using var factory = new AuthApiFactory();
            using var client = factory.CreateClient();
            HttpResponseMessage? last = null;
            for (var i = 0; i < 6; i++)
            {
                using var request = BootstrapRequest("wrong-bootstrap-token");
                last = await client.SendAsync(request, cancellationToken: TestContext.Current.CancellationToken);
            }

            Assert.Equal(HttpStatusCode.TooManyRequests, last!.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", previousLimit);
            Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", previousWindow);
        }
    }

    [Fact]
    public async Task RecoverAdminEndpoint_RateLimited()
    {
        var previousLimit = Environment.GetEnvironmentVariable("RATE_LIMIT_PER_WINDOW");
        var previousWindow = Environment.GetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS");
        Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", "5");
        Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", "60");
        try
        {
            await using var factory = new AuthApiFactory();
            using var client = factory.CreateClient();
            HttpResponseMessage? last = null;
            for (var i = 0; i < 6; i++)
            {
                using var request = RecoverRequest("wrong-recovery-token");
                last = await client.SendAsync(request, cancellationToken: TestContext.Current.CancellationToken);
            }

            Assert.Equal(HttpStatusCode.TooManyRequests, last!.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", previousLimit);
            Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", previousWindow);
        }
    }

    [Fact]
    public async Task AuthReadEndpoints_RateLimited_SeparateFromAuth()
    {
        Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", "20");
        Environment.SetEnvironmentVariable("RATE_LIMIT_READ_PER_WINDOW", "3");
        Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", "60");
        try
        {
            await using var factory = new AuthApiFactory();
            var client = factory.CreateClient();

            for (var i = 0; i < 3; i++)
            {
                var ok = await client.GetAsync("/v1/auth/options", cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            }

            var limited = await client.GetAsync("/v1/auth/options", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

            var me = await client.GetAsync("/v1/auth/me", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.TooManyRequests, me.StatusCode);

            var login = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "nobody", Password = "x" }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RATE_LIMIT_PER_WINDOW", null);
            Environment.SetEnvironmentVariable("RATE_LIMIT_READ_PER_WINDOW", null);
            Environment.SetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS", null);
        }
    }

    [Fact]
    public async Task Version_Anonymous_Ok()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var response = await client.GetAsync("/v1/version", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var version = json.GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Contains('.', version);
    }


    [Fact]
    public async Task OrganizationCreation_IsBlockedByInviteOnlySaaSAlpha()
    {
        await using var factory = new AuthApiFactory(inviteOnly: true);
        var client = factory.CreateClient();
        var jwt = await BootstrapJwt(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await client.PostAsJsonAsync(
            "/v1/orgs",
            new { name = "Self-service must be disabled" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("provisioned by the ProjectBeacon platform operator", body, StringComparison.Ordinal);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        using (TenantScope.EnterUnscoped())
            Assert.Empty(await db.Orgs.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateReport_UsesAuthenticatedActorInsteadOfBodySuppliedCreator()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var jwt = await BootstrapJwt(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        Guid adminId;
        using (TenantScope.EnterUnscoped())
            adminId = await db.Users.Where(user => user.IsAdmin)
                .Select(user => user.Id)
                .SingleAsync(TestContext.Current.CancellationToken);

        using var orgResponse = await client.PostAsJsonAsync(
            "/v1/orgs",
            new { name = "Report attribution" },
            cancellationToken: TestContext.Current.CancellationToken);
        orgResponse.EnsureSuccessStatusCode();
        var org = await orgResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var orgId = org.GetProperty("id").GetGuid();

        using var projectResponse = await client.PostAsJsonAsync(
            "/v1/projects",
            new { name = "Attribution test", orgId },
            cancellationToken: TestContext.Current.CancellationToken);
        projectResponse.EnsureSuccessStatusCode();
        var project = await projectResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var projectId = project.GetProperty("id").GetGuid();

        var forgedCreatorId = Guid.NewGuid();
        using var reportResponse = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId:D}/reports",
            new
            {
                createdByType = "system",
                createdById = forgedCreatorId.ToString("D")
            },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, reportResponse.StatusCode);

        var report = await reportResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("user", report.GetProperty("createdByType").GetString());
        Assert.Equal(adminId.ToString("D"), report.GetProperty("createdById").GetString());
        Assert.NotEqual(forgedCreatorId.ToString("D"), report.GetProperty("createdById").GetString());
    }

    [Fact]
    public async Task ListReports_NonMemberReceivesForbiddenInsteadOfEmptySuccess()
    {
        await using var factory = new AuthApiFactory();
        var ownerClient = factory.CreateClient();
        var ownerJwt = await BootstrapJwt(ownerClient);
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerJwt);

        using var orgResponse = await ownerClient.PostAsJsonAsync(
            "/v1/orgs",
            new { name = "Report access" },
            cancellationToken: TestContext.Current.CancellationToken);
        orgResponse.EnsureSuccessStatusCode();
        var org = await orgResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var orgId = org.GetProperty("id").GetGuid();

        using var projectResponse = await ownerClient.PostAsJsonAsync(
            "/v1/projects",
            new { name = "Private reports", orgId },
            cancellationToken: TestContext.Current.CancellationToken);
        projectResponse.EnsureSuccessStatusCode();
        var project = await projectResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var projectId = project.GetProperty("id").GetGuid();

        using var reportResponse = await ownerClient.PostAsJsonAsync(
            $"/v1/projects/{projectId:D}/reports",
            new { },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, reportResponse.StatusCode);

        var outsiderClient = factory.CreateClient();
        using var registration = await outsiderClient.PostAsJsonAsync(
            "/v1/auth/register",
            new { login = "outsider", email = "outsider@test.com", password = "password1" },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, registration.StatusCode);

        using var loginResponse = await outsiderClient.PostAsJsonAsync(
            "/v1/auth/login",
            new { Login = "outsider", Password = "password1" },
            cancellationToken: TestContext.Current.CancellationToken);
        loginResponse.EnsureSuccessStatusCode();
        var login = await loginResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var outsiderJwt = login.GetProperty("token").GetString();
        outsiderClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsiderJwt);

        using var denied = await outsiderClient.GetAsync(
            $"/v1/projects/{projectId:D}/reports",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Register_Open_CreatesUser()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/v1/auth/register", new
        {
            login = "bob",
            email = "bob@test.com",
            password = "password1"
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Logout_RevokesPreviouslyIssuedJwtImmediately()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var jwt = await BootstrapJwt(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        var before = await client.GetAsync("/v1/auth/me", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        var logout = await client.PostAsync("/v1/auth/logout", content: null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        var after = await client.GetAsync("/v1/auth/me", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BeaconDbContext>();
        using (TenantScope.EnterUnscoped())
        {
            var logoutEvent = await db.AuditEvents.SingleAsync(
                item => item.Action == "account.logout",
                TestContext.Current.CancellationToken);
            Assert.Equal(ProjectBeacon.Domain.Entities.Audit.AuditActorKind.Human, logoutEvent.ActorKind);
            Assert.Equal("User", logoutEvent.TargetType);
            Assert.NotNull(logoutEvent.ActorUserId);
            Assert.Equal(logoutEvent.ActorUserId.Value.ToString(), logoutEvent.TargetId);
        }
    }

    [Fact]
    public async Task ForgotPassword_AlwaysOk()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/v1/auth/forgot-password", new { email = "nobody@test.com" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ProjectInvite_CreateAndAcceptViaRegister()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var jwt = await BootstrapJwt(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        var org = await client.PostAsJsonAsync("/v1/orgs", new { name = "Org" }, cancellationToken: TestContext.Current.CancellationToken);
        org.EnsureSuccessStatusCode();
        var orgJson = await org.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var orgId = orgJson.GetProperty("id").GetGuid();
        var project = await client.PostAsJsonAsync("/v1/projects", new { name = "P", orgId }, cancellationToken: TestContext.Current.CancellationToken);
        project.EnsureSuccessStatusCode();
        var projectId = (await project.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("id").GetGuid();

        var invite = await client.PostAsJsonAsync($"/v1/projects/{projectId}/invites", new
        {
            email = "bob@test.com",
            role = "Member"
        }, cancellationToken: TestContext.Current.CancellationToken);
        invite.EnsureSuccessStatusCode();
        var inviteJson = await invite.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var token = inviteJson.GetProperty("token").GetString();
        Assert.StartsWith("bci_", token);

        client.DefaultRequestHeaders.Authorization = null;
        var preview = await client.GetAsync($"/v1/invites/{token}", cancellationToken: TestContext.Current.CancellationToken);
        preview.EnsureSuccessStatusCode();

        var registered = await client.PostAsJsonAsync("/v1/auth/register", new
        {
            login = "bob",
            email = "bob@test.com",
            password = "password1",
            inviteToken = token
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
    }

    private static async Task<string> BootstrapJwt(HttpClient client)
    {
        var bootstrap = await client.SendAsync(BootstrapRequest(AuthApiFactory.BootstrapToken));
        bootstrap.EnsureSuccessStatusCode();
        var bootJson = await bootstrap.Content.ReadFromJsonAsync<JsonElement>();
        var password = bootJson.GetProperty("password").GetString();
        var login = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "admin", Password = password });
        login.EnsureSuccessStatusCode();
        var json = await login.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task ApiHost_V1RequiresAuth_AndAssemblyIsApi()
    {
        Assert.Equal("ProjectBeacon.API", typeof(Program).Assembly.GetName().Name);
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var health = await client.GetAsync("/health", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(health.IsSuccessStatusCode, await health.Content.ReadAsStringAsync(cancellationToken: TestContext.Current.CancellationToken));
        var orgs = await client.GetAsync("/v1/orgs", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, orgs.StatusCode);
    }

    [Fact]
    public async Task RecoverAdmin_ValidToken_ResetsPassword()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var bootstrap = await client.SendAsync(BootstrapRequest(AuthApiFactory.BootstrapToken), cancellationToken: TestContext.Current.CancellationToken);
        bootstrap.EnsureSuccessStatusCode();
        var bootJson = await bootstrap.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var oldPassword = bootJson.GetProperty("password").GetString()!;

        var recover = await client.SendAsync(RecoverRequest(AuthApiFactory.RecoveryToken), cancellationToken: TestContext.Current.CancellationToken);
        recover.EnsureSuccessStatusCode();
        var recoverJson = await recover.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var newPassword = recoverJson.GetProperty("password").GetString()!;
        Assert.NotEqual(oldPassword, newPassword);

        var oldLogin = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "admin", Password = oldPassword }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        var newLogin = await client.PostAsJsonAsync("/v1/auth/login", new { Login = "admin", Password = newPassword }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
    }

    [Fact]
    public async Task RecoverAdmin_BootstrapTokenIsNotAccepted()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var bootstrap = await client.SendAsync(
            BootstrapRequest(AuthApiFactory.BootstrapToken),
            cancellationToken: TestContext.Current.CancellationToken);
        bootstrap.EnsureSuccessStatusCode();

        var response = await client.SendAsync(
            RecoverRequest(AuthApiFactory.BootstrapToken),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RecoverAdmin_InvalidToken_Unauthorized()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var bootstrap = await client.SendAsync(BootstrapRequest(AuthApiFactory.BootstrapToken), cancellationToken: TestContext.Current.CancellationToken);
        bootstrap.EnsureSuccessStatusCode();

        var response = await client.SendAsync(RecoverRequest("wrong-token"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RecoverAdmin_NoAdmin_BadRequest()
    {
        await using var factory = new AuthApiFactory();
        var client = factory.CreateClient();
        var response = await client.SendAsync(RecoverRequest(AuthApiFactory.RecoveryToken), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RecoverAdmin_TokenNotConfigured_Unauthorized()
    {
        await using var factory = new AuthApiFactory(configureRecoveryToken: false);
        var client = factory.CreateClient();
        var response = await client.SendAsync(RecoverRequest(AuthApiFactory.RecoveryToken), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static HttpRequestMessage BootstrapRequest(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/bootstrap");
        request.Content = JsonContent.Create(new { });
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage RecoverRequest(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/auth/recover-admin");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
}

public class AuthApiFactory : WebApplicationFactory<Program>
{
    public const string BootstrapToken = "test-bootstrap-token";
    public const string RecoveryToken = "test-admin-recovery-token";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly bool _configureBootstrapToken;
    private readonly bool _configureRecoveryToken;
    private readonly bool _inviteOnly;

    public AuthApiFactory(
        bool configureBootstrapToken = true,
        bool inviteOnly = false,
        bool configureRecoveryToken = true)
    {
        _configureBootstrapToken = configureBootstrapToken;
        _configureRecoveryToken = configureRecoveryToken;
        _inviteOnly = inviteOnly;
        Environment.SetEnvironmentVariable("POSTGRES_PASSWORD", "test");
        Environment.SetEnvironmentVariable("BOOTSTRAP_ADMIN_TOKEN", _configureBootstrapToken ? BootstrapToken : "");
        Environment.SetEnvironmentVariable("ADMIN_RECOVERY_TOKEN", _configureRecoveryToken ? RecoveryToken : "");
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ASPNETCORE_ENVIRONMENT", "Testing");
        builder.UseSetting("JWT:Secret", "ProjectBeacon-JWT-Secret-Key-Must-Be-At-Least-32-Characters-Long");
        builder.UseSetting("BOOTSTRAP_ADMIN_TOKEN", _configureBootstrapToken ? BootstrapToken : "");
        builder.UseSetting("ADMIN_RECOVERY_TOKEN", _configureRecoveryToken ? RecoveryToken : "");
        builder.UseSetting("AUTH_LOCAL_INVITE_ONLY", _inviteOnly ? "true" : "false");
        builder.ConfigureServices(services =>
        {
            foreach (var descriptor in services.ToList())
            {
                var typeName = descriptor.ServiceType.FullName ?? string.Empty;
                var implName = descriptor.ImplementationType?.FullName ?? string.Empty;
                if (typeName.Contains("BeaconDbContext", StringComparison.Ordinal) ||
                    implName.Contains("BeaconDbContext", StringComparison.Ordinal) ||
                    typeName.Contains("EntityFrameworkCore", StringComparison.Ordinal) ||
                    implName.Contains("Npgsql", StringComparison.Ordinal))
                {
                    services.Remove(descriptor);
                }
            }

            services.AddDbContext<BeaconDbContext>(o => o.UseSqlite(_connection));
            services.AddScoped<IDbContextFactory<BeaconDbContext>, BeaconDbFactory>();

            foreach (var descriptor in services.Where(x => x.ServiceType == typeof(IEntitlementService)).ToList())
                services.Remove(descriptor);
            services.AddSingleton<IEntitlementService, AllowAllEntitlementService>();
            using var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();
            scope.ServiceProvider.GetRequiredService<BeaconDbContext>().Database.EnsureCreated();
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _connection.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class AllowAllEntitlementService : IEntitlementService
{
    public Task<Result<OrganizationEntitlement?>> GetEffectiveAsync(Guid orgId, CancellationToken ct = default)
        => Task.FromResult(Result.Ok<OrganizationEntitlement?>(null));

    public Task<Result<OrganizationEntitlement?>> GetForOperatorAsync(AdminActor actor, Guid orgId, CancellationToken ct = default)
        => Task.FromResult(Result.Ok<OrganizationEntitlement?>(null));

    public Task<Result<IReadOnlyList<OrganizationEntitlement>>> ListForOperatorAsync(AdminActor actor, Guid orgId, CancellationToken ct = default)
        => Task.FromResult(Result.Ok<IReadOnlyList<OrganizationEntitlement>>(Array.Empty<OrganizationEntitlement>()));

    public Task<Result<EntitlementDecision>> EvaluateAsync(Guid orgId, EntitlementRequirement requirement, CancellationToken ct = default)
        => Task.FromResult(Result.Ok(new EntitlementDecision(true)));

    public Task<Result<OrganizationEntitlement>> GrantAsync(GrantOrganizationEntitlementRequest request, AdminActor actor, CancellationToken ct = default)
        => Task.FromResult(Result.Failure<OrganizationEntitlement>("Not supported by the API test entitlement stub."));

    public Task<Result> RevokeAsync(Guid entitlementId, string reason, AdminActor actor, CancellationToken ct = default)
        => Task.FromResult(Result.Failure("Not supported by the API test entitlement stub."));

    public Task<Result<OrganizationEntitlement>> ConvertAlphaToProductionAsync(ConvertAlphaToProductionRequest request, AdminActor actor, CancellationToken ct = default)
        => Task.FromResult(Result.Failure<OrganizationEntitlement>("Not supported by the API test entitlement stub."));
}

