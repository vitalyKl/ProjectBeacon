using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ProjectBeacon.Web.Extensions;

/// <summary>
/// Fires on circuit open and on every reconnect (OnConnectionUpAsync). Rebinds the
/// circuit's tenant to the live membership immediately, so a reconnect after a
/// membership change does not wait for the 60-second revalidation tick.
/// </summary>
public sealed class CircuitTenantRebindHandler : CircuitHandler
{
    private readonly IServiceProvider _scope;
    private readonly CircuitRevalidatingAuthenticationStateProvider _auth;
    private readonly ILogger _logger;

    public CircuitTenantRebindHandler(
        IServiceProvider scope,
        CircuitRevalidatingAuthenticationStateProvider auth,
        ILoggerFactory loggerFactory)
    {
        _scope = scope;
        _auth = auth;
        _logger = loggerFactory.CreateLogger<CircuitTenantRebindHandler>();
    }

    public override async Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
#pragma warning disable BL0013 // The handler is per-circuit and lives only for the circuit lifetime; there is no long-lived subscription to hold. The state read below is deliberately revalidated against live tenant membership on every connection up.
        var state = await _auth.GetAuthenticationStateAsync();
#pragma warning restore BL0013
        var valid = await CircuitTenantRevalidation.RevalidateAsync(_scope, state.User, _logger, cancellationToken);
        if (!valid)
        {
            // Mirrors the framework's ForceSignOut: flip the circuit to an anonymous user.
            _auth.SetAuthenticationState(
                Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));
        }
        await base.OnConnectionUpAsync(circuit, cancellationToken);
    }
}
