namespace ProjectBeacon.Infrastructure.Http;

using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

/// <summary>
/// Adds per-client-IP and authenticated-user rate limits for sensitive endpoints.
/// Rejection is HTTP 429 as problem+json.
/// </summary>
public static class AuthRateLimiter
{
    /// <summary>
    /// Cookie-login form endpoints whose browser form submissions are redirected back to
    /// the login page on rejection instead of receiving a raw problem+json body.
    /// </summary>
    private static readonly Dictionary<string, string> CookieLoginFormRedirects = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/v1/auth/cookie-login"] = "/login?error=rate_limited",
        ["/v1/auth/control-cookie-login"] = "/control/login?error=rate_limited"
    };

    public static void Configure(
        RateLimiterOptions options,
        int permitLimit,
        int windowSeconds,
        int readPermitLimit = 60,
        int attachmentUploadPermitLimit = 10)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = (ctx, ct) =>
        {
            // The cookie-login pages submit plain browser forms: a problem+json body would
            // render as raw JSON. Send those navigations back to the matching login page
            // with an error code the page maps to a localized message. API clients still
            // receive the 429 problem+json.
            var request = ctx.HttpContext.Request;
            if (IsCookieLoginFormPost(request)
                && CookieLoginFormRedirects.TryGetValue(request.Path.Value ?? string.Empty, out var redirectTo))
            {
                ctx.HttpContext.Response.Redirect(redirectTo);
                return new ValueTask(Task.CompletedTask);
            }
            return new ValueTask(ProblemJson.WriteAsync(
                ctx.HttpContext,
                StatusCodes.Status429TooManyRequests,
                "Too Many Requests",
                "https://tools.ietf.org/html/rfc6585#section-4",
                "Too many requests.",
                ct));
        };

        // The global limiter supplies an independent client-IP bucket. It only activates
        // on endpoints that opted into one of the named policies below.
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        {
            var policyName = context.GetEndpoint()?.Metadata
                .GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
            var permits = policyName switch
            {
                "auth" => permitLimit,
                "auth-read" => readPermitLimit,
                "attachment-upload" => attachmentUploadPermitLimit,
                _ => 0
            };

            if (permits <= 0)
                return RateLimitPartition.GetNoLimiter("unlimited");

            var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var key = $"{policyName}:{remoteIp}";
            return RateLimitPartition.GetFixedWindowLimiter(
                key,
                _ => CreateOptions(permits, windowSeconds));
        });

        // The endpoint policy adds a second, independent bucket for authenticated users.
        // Anonymous requests continue to be protected by the client-IP global limiter.
        options.AddPolicy("auth", context => UserPartition(context, "auth", permitLimit, windowSeconds));
        options.AddPolicy("auth-read", context => UserPartition(context, "auth-read", readPermitLimit, windowSeconds));
        options.AddPolicy("attachment-upload", context =>
            UserPartition(context, "attachment-upload", attachmentUploadPermitLimit, windowSeconds));
    }

    /// <summary>
    /// True for the browser form POSTs to the cookie-login endpoints. Those navigations
    /// expect HTML back, so rejection must redirect instead of writing problem+json.
    /// </summary>
    private static bool IsCookieLoginFormPost(HttpRequest request) =>
        request.Method == HttpMethods.Post
        && request.Headers.Accept.Any(value =>
            value is not null && value.Contains("text/html", StringComparison.OrdinalIgnoreCase));

    private static RateLimitPartition<string> UserPartition(
        HttpContext context,
        string policyName,
        int permits,
        int seconds)
    {
        if (context.User.Identity?.IsAuthenticated != true)
            return RateLimitPartition.GetNoLimiter("anonymous");

        var subject = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(subject, out var userId) || userId == Guid.Empty)
            return RateLimitPartition.GetNoLimiter("anonymous");

        return RateLimitPartition.GetFixedWindowLimiter(
            $"{policyName}:user:{userId:N}",
            _ => CreateOptions(permits, seconds));
    }

    private static FixedWindowRateLimiterOptions CreateOptions(int permits, int seconds) => new()
    {
        PermitLimit = Math.Max(1, permits),
        Window = TimeSpan.FromSeconds(Math.Max(1, seconds)),
        AutoReplenishment = true,
        QueueLimit = 0
    };
}
