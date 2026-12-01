using ProjectBeacon.Application;
using ProjectBeacon.Application.Operations;
using ProjectBeacon.Infrastructure;
using ProjectBeacon.Infrastructure.Data;
using ProjectBeacon.Infrastructure.Http;
using ProjectBeacon.Infrastructure.Security;
using ProjectBeacon.API.Auth;
using ProjectBeacon.API.Endpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;

EnvFile.Load();

var builder = WebApplication.CreateBuilder(args);

var connectionString = PostgresConnection.Resolve(builder.Configuration);

var jwtSecret = JwtSecretPolicy.EnsureConfigured(
    builder.Configuration["JWT:Secret"],
    builder.Environment.EnvironmentName);

// Fail-fast: resolve the data-protection keys at startup. The JWT secret signs tokens
// only; it never becomes the current data key.
DataKeyPolicy.ResolveDataKeys(builder.Configuration, builder.Environment.EnvironmentName);

builder.Services.AddInfrastructure(connectionString);
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddPlatformHeartbeat(PlatformServiceKind.Api, builder.Environment.EnvironmentName);
builder.Services.AddApplicationHandlers();

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = "ProjectBeacon",
        ValidAudience = "ProjectBeaconAPI",
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(jwtSecret.PadRight(64).Substring(0, 64)))
    };
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = async ctx =>
        {
            var valid = await UserSessionVersionValidator.ValidateAsync(
                ctx.HttpContext.RequestServices,
                ctx.Principal,
                ctx.HttpContext.RequestAborted);
            if (!valid)
                ctx.Fail("The account session is no longer valid.");
        },
        OnChallenge = async ctx =>
        {
            ctx.HandleResponse();
            await ProblemJson.WriteAsync(
                ctx.HttpContext,
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                "Authentication is required.");
        }
    };
});

builder.Services.AddAuthorization();
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        ctx.ProblemDetails.Extensions["traceId"] = Activity.Current?.Id ?? ctx.HttpContext.TraceIdentifier;
    };
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var rateLimitPerWindow = int.TryParse(
    Environment.GetEnvironmentVariable("RATE_LIMIT_PER_WINDOW"), out var perWindow)
    ? perWindow : 5;

var rateLimitWindowSeconds = int.TryParse(
    Environment.GetEnvironmentVariable("RATE_LIMIT_WINDOW_SECONDS"), out var windowSecs)
    ? windowSecs : 60;

var rateLimitReadPerWindow = int.TryParse(
    Environment.GetEnvironmentVariable("RATE_LIMIT_READ_PER_WINDOW"), out var readPerWindow)
    ? readPerWindow : 60;

var attachmentUploadRateLimit = int.TryParse(
    Environment.GetEnvironmentVariable("RATE_LIMIT_ATTACHMENT_UPLOADS_PER_WINDOW"), out var attachmentUploads)
    ? attachmentUploads : 10;

builder.Services.AddRateLimiter(options =>
    AuthRateLimiter.Configure(
        options,
        rateLimitPerWindow,
        rateLimitWindowSeconds,
        rateLimitReadPerWindow,
        attachmentUploadRateLimit));
builder.Services.AddSingleton(new ApiTokenIdentityRateLimiter(
    rateLimitPerWindow, rateLimitWindowSeconds, rateLimitReadPerWindow, attachmentUploadRateLimit));

var app = builder.Build();

// Fail-closed role guard: skipped in Testing and on hosts without Postgres
// (WebApplicationFactory test hosts run on in-memory SQLite).
if (!app.Environment.IsEnvironment("Testing") && PostgresConnection.IsPostgresBacked(app.Services))
{
    await PostgresConnection.EnforceAppRoleAsync(
        connectionString,
        app.Environment.IsProduction(),
        app.Services.GetRequiredService<ILogger<Program>>());
}

app.UseBeaconExceptionHandler();
// Keep proxy trust validation before routing and rate limiting. Untrusted forwarded
// headers are ignored by the shared factory's explicit KnownProxies/KnownNetworks list.
app.UseForwardedHeaders(ForwardedHeadersOptionsFactory.Create(app.Configuration));
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
// The standalone API host never serves operator-console or bootstrap/recovery routes.
app.UseMiddleware<PublicApiOperatorRouteMiddleware>();
// Wrap token/device boundaries, tenant isolation and endpoint authorization so every
// explicit HTTP 403 on a versioned API route is observed.
app.UseMiddleware<AuditDeniedRequestMiddleware>();
app.UseMiddleware<ApiTokenAuthMiddleware>();
app.UseMiddleware<ApiTokenIdentityRateLimitMiddleware>();
app.UseMiddleware<DeviceActorBoundaryMiddleware>();
app.UseMiddleware<TenantIsolationMiddleware>();
app.UseMiddleware<OrganizationEntitlementMiddleware>();
app.UseAuthorization();

app.MapBeaconApi();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

if (app.Environment.IsEnvironment("Testing"))
{
    app.MapGet("/v1/__test/unhandled", _ => throw new InvalidOperationException("test unhandled exception")).AllowAnonymous();
    app.MapGet("/v1/__test/concurrency-conflict", _ =>
        throw new DbUpdateConcurrencyException("test concurrency conflict")).AllowAnonymous();
    app.MapPost("/v1/__test/bad-request",
        new Func<int?, Task<IResult>>(status => throw new BadHttpRequestException("test bad request", status ?? 400))).AllowAnonymous();
}

app.Run();

/// <summary>
/// API host entry point. Calls <c>MapBeaconApi</c> so every <c>/v1</c> group is mapped, and maps <c>GET /health</c> with no auth filter in this file.
/// In the Testing environment also maps <c>GET /v1/__test/unhandled</c>,
/// <c>GET /v1/__test/concurrency-conflict</c>, and <c>POST /v1/__test/bad-request</c>
/// with no auth filter in this file.
/// </summary>
public partial class Program { }
