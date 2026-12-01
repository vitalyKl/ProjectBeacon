namespace ProjectBeacon.Web.Authentication;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using ProjectBeacon.API.Auth;

/// <summary>
/// Client-circuit route guard for deployments that split customer Web and the operator Control Plane.
/// HTTP middleware is the primary boundary; this guard also blocks client-side Blazor navigation
/// within an existing circuit, where no new HTTP request passes through middleware.
/// </summary>
public static class ControlPlaneHostGuard
{
    private const string DefaultControlHost = "control.projectbeacon.tech";

    public static bool IsCurrentHost(NavigationManager navigation, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(configuration);

        var expectedHost = NormalizeHost(
            configuration["Control:Host"]
            ?? Environment.GetEnvironmentVariable("CONTROL_HOST")
            ?? DefaultControlHost);
        var currentHost = NormalizeHost(navigation.ToAbsoluteUri(navigation.Uri).Host);

        return string.Equals(currentHost, expectedHost, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRouteAllowed(NavigationManager navigation, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(configuration);

        var uri = navigation.ToAbsoluteUri(navigation.Uri);
        var currentHost = NormalizeHost(uri.Host);
        var path = new PathString(uri.AbsolutePath);
        var controlHost = NormalizeHost(
            configuration["Control:Host"]
            ?? Environment.GetEnvironmentVariable("CONTROL_HOST")
            ?? DefaultControlHost);
        var mode = (configuration["Control:DeploymentMode"]
            ?? Environment.GetEnvironmentVariable("BEACON_HOST_MODE")
            ?? "combined").Trim().ToLowerInvariant();

        if (mode == "customer")
        {
            var customerHost = ControlHostMiddleware.ResolveCustomerHost(configuration);
            return customerHost is not null
                && string.Equals(currentHost, customerHost, StringComparison.OrdinalIgnoreCase)
                && !ControlHostMiddleware.IsControlOnlyPath(path);
        }

        if (mode == "control")
        {
            return string.Equals(currentHost, controlHost, StringComparison.OrdinalIgnoreCase)
                && ControlHostMiddleware.IsAllowedOnControlHost(path);
        }

        if (mode == "combined")
        {
            return string.Equals(currentHost, controlHost, StringComparison.OrdinalIgnoreCase)
                ? ControlHostMiddleware.IsAllowedOnControlHost(path)
                : !ControlHostMiddleware.IsControlOnlyPath(path);
        }

        return false;
    }

    private static string NormalizeHost(string value) =>
        value.Trim().TrimEnd('.');
}
