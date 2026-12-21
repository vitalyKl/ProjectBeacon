using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using System.Text.Json.Serialization;
using MudBlazor;
using MudBlazor.Services;
using ProjectBeacon.Application;
using ProjectBeacon.Infrastructure;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Application.Operations;
using ProjectBeacon.Infrastructure.Http;
using ProjectBeacon.Infrastructure.Security;
using ProjectBeacon.Web.Startup;
using ProjectBeacon.Web.Authentication;
using ProjectBeacon.Web.Shared;

namespace ProjectBeacon.Web.Extensions;
/// <summary>
/// Registers the Web host: database, JWT, rate limits, MudBlazor, and the supported cultures en, ru, de, ja, and zh.
/// </summary>
public static class ServiceCollectionExtensions
{
    private const string DefaultControlHost = "control.projectbeacon.tech";
    private static readonly string[] SupportedCultures = ["en", "ru", "de", "ja", "zh"];

    public static IServiceCollection ConfigureServices(this IServiceCollection services, IConfiguration configuration, string environmentName)
    {
        var connectionString = ProjectBeacon.Infrastructure.Data.PostgresConnection.Resolve(configuration);

        var jwtSecret = JwtSecretPolicy.EnsureConfigured(configuration["JWT:Secret"], environmentName);
        var controlHost = (configuration["Control:Host"]
            ?? Environment.GetEnvironmentVariable("CONTROL_HOST")
            ?? DefaultControlHost).Trim().TrimEnd('.');

        // Fail-fast: resolve the data-protection keys at startup. The JWT secret signs tokens
        // only; it never becomes the current data key.
        DataKeyPolicy.ResolveDataKeys(configuration, environmentName);

        var postgresContainerName = Environment.GetEnvironmentVariable("BEACON_POSTGRES_CONTAINER_NAME");
        services.Configure<DockerPostgresConfig>(config =>
        {
            config.PostgresPassword = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD");
            if (!string.IsNullOrWhiteSpace(postgresContainerName))
                config.ContainerName = postgresContainerName;
        });

        services.AddSingleton<DockerPostgresHelper>();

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

        services.AddRateLimiter(options =>
            ProjectBeacon.Infrastructure.Http.AuthRateLimiter.Configure(
                options, rateLimitPerWindow, rateLimitWindowSeconds, rateLimitReadPerWindow, attachmentUploadRateLimit));
        services.AddSingleton(new ProjectBeacon.Infrastructure.Http.ApiTokenIdentityRateLimiter(
            rateLimitPerWindow, rateLimitWindowSeconds, rateLimitReadPerWindow, attachmentUploadRateLimit));

        services.AddAuthentication(options =>
        {
            options.DefaultScheme = "smart";
            options.DefaultAuthenticateScheme = "smart";
            options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = "smart";
        })
        .AddPolicyScheme("smart", "JWT, customer cookie, or Control Plane cookie", options =>
        {
            options.ForwardDefaultSelector = ctx =>
            {
                // The control host accepts only its own host-scoped operator cookie.
                // Customer JWTs and customer cookies are never an alternate login path there.
                if (string.Equals(ctx.Request.Host.Host.TrimEnd('.'), controlHost, StringComparison.OrdinalIgnoreCase))
                    return ControlAuthenticationDefaults.Scheme;

                var header = ctx.Request.Headers.Authorization.ToString();
                if (header.StartsWith("Bearer bcn_", StringComparison.OrdinalIgnoreCase)
                    || header.StartsWith("Bearer bcd_", StringComparison.OrdinalIgnoreCase))
                    return CookieAuthenticationDefaults.AuthenticationScheme;
                if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    return JwtBearerDefaults.AuthenticationScheme;
                return CookieAuthenticationDefaults.AuthenticationScheme;
            };
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            // Fail-closed in Production: the auth cookie must always carry Secure, even
            // behind a proxy that strips or fails to forward the scheme.
            options.Cookie.SecurePolicy =
                string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase)
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.ExpireTimeSpan = TimeSpan.FromHours(24);
            options.SlidingExpiration = true;
            options.LoginPath = "/login";
            options.LogoutPath = "/logout";
            options.Cookie.Name = "BeaconAuth";
            options.Events.OnValidatePrincipal = async ctx =>
            {
                var valid = await UserSessionVersionValidator.ValidateAsync(
                    ctx.HttpContext.RequestServices,
                    ctx.Principal,
                    ctx.HttpContext.RequestAborted);
                if (!valid)
                    ctx.RejectPrincipal();
            };
            options.Events.OnRedirectToLogin = ctx =>
                ctx.HttpContext.Request.Path.StartsWithSegments("/v1")
                    ? ProblemJson.WriteAsync(ctx.HttpContext, StatusCodes.Status401Unauthorized, "Unauthorized",
                        "https://tools.ietf.org/html/rfc9110#section-15.5.2", "Authentication is required.")
                    : Redirect(ctx);
            options.Events.OnRedirectToAccessDenied = ctx =>
                ctx.HttpContext.Request.Path.StartsWithSegments("/v1")
                    ? ProblemJson.WriteAsync(ctx.HttpContext, StatusCodes.Status403Forbidden, "Forbidden",
                        "https://tools.ietf.org/html/rfc9110#section-15.5.4", "Forbidden.")
                    : Redirect(ctx);
        })
        .AddCookie(ControlAuthenticationDefaults.Scheme, options =>
        {
            // Separate host-only session for the operator Control Plane. Do not set Cookie.Domain.
            options.Cookie.Name = ControlAuthenticationDefaults.CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
            options.Cookie.SecurePolicy =
                string.Equals(environmentName, "Production", StringComparison.OrdinalIgnoreCase)
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
            options.LoginPath = "/control/login";
            options.LogoutPath = "/control/logout";
            options.Events.OnValidatePrincipal = async ctx =>
            {
                var valid = await UserSessionVersionValidator.ValidateAsync(
                    ctx.HttpContext.RequestServices,
                    ctx.Principal,
                    ctx.HttpContext.RequestAborted);
                if (!valid)
                    ctx.RejectPrincipal();
            };
            options.Events.OnRedirectToLogin = ctx =>
                ctx.HttpContext.Request.Path.StartsWithSegments("/v1")
                    ? ProblemJson.WriteAsync(ctx.HttpContext, StatusCodes.Status401Unauthorized, "Unauthorized",
                        "https://tools.ietf.org/html/rfc9110#section-15.5.2", "Control Plane authentication is required.")
                    : Redirect(ctx);
            options.Events.OnRedirectToAccessDenied = ctx =>
                ctx.HttpContext.Request.Path.StartsWithSegments("/v1")
                    ? ProblemJson.WriteAsync(ctx.HttpContext, StatusCodes.Status403Forbidden, "Forbidden",
                        "https://tools.ietf.org/html/rfc9110#section-15.5.4", "Operator access is required.")
                    : Redirect(ctx);
        })
        .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
        {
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
                }
            };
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
        });

        services.AddAuthorization();
        services.AddProblemDetails(options =>
        {
            options.CustomizeProblemDetails = ctx =>
            {
                ctx.ProblemDetails.Extensions["traceId"] = Activity.Current?.Id ?? ctx.HttpContext.TraceIdentifier;
            };
        });
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        services.AddCascadingAuthenticationState();
        services.AddMudServices(options =>
        {
            options.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomCenter;
        });
        services.AddUiNotifications();
        services.AddRazorComponents().AddInteractiveServerComponents();
        // Revalidate circuit identity/tenant on a 60s tick and on every reconnect.
        // Registered after the framework's TryAddScoped so it wins base-type resolution.
        services.AddScoped<CircuitRevalidatingAuthenticationStateProvider>();
        services.AddScoped<AuthenticationStateProvider>(
            sp => sp.GetRequiredService<CircuitRevalidatingAuthenticationStateProvider>());
        services.AddScoped<CircuitHandler, CircuitTenantRebindHandler>();
        services.AddLocalization();
        services.AddInfrastructure(connectionString);
        if (!string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase))
        {
            var deploymentMode = (configuration["Control:DeploymentMode"]
                ?? Environment.GetEnvironmentVariable("BEACON_HOST_MODE")
                ?? "combined").Trim();
            var platformService = string.Equals(deploymentMode, "control", StringComparison.OrdinalIgnoreCase)
                ? PlatformServiceKind.ControlPlane
                : PlatformServiceKind.Web;
            services.AddPlatformHeartbeat(platformService, environmentName);
        }
        services.AddApplicationHandlers();
        // Postgres-backed hosts persist the Data Protection key ring in the database;
        // other hosts (in-memory test databases) keep the framework's default ring.
        services.AddBeaconDataProtection(configuration, environmentName);

        services.AddTransient<ILlamaSwapProxy, ProjectBeacon.Application.Devices.DeviceLlamaSwapProxy>();
        services.AddHttpContextAccessor();
        services.AddScoped<ProjectBeacon.Web.Theme.BeaconThemeState>();
        services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskDetailState>();
        services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskWorkspaceState>();
        services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskReviewersState>();
        services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskProposalsState>();
        services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskContentHistoryState>();
        services.AddScoped(sp =>
        {
            var nav = sp.GetRequiredService<NavigationManager>();
            return new HttpClient { BaseAddress = new Uri(nav.BaseUri) };
        });
        services.AddEndpointsApiExplorer();

        return services;
    }

    public static string[] GetSupportedCultures() => SupportedCultures;

    private static Task Redirect(RedirectContext<CookieAuthenticationOptions> ctx)
    {
        ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    }
}
