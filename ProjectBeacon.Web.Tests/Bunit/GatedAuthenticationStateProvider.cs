using Microsoft.AspNetCore.Components.Authorization;
using System.Security.Claims;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// AuthenticationStateProvider that returns the seeded principal immediately until
/// <see cref="ArmBlocking"/> is called; afterwards every GetAuthenticationStateAsync awaits
/// <see cref="Release"/>. Dialog saves resolve the actor from this provider as their first
/// await, so a test can hold a save mid-flight and observe the busy state (PB-09).
/// </summary>
internal sealed class GatedAuthenticationStateProvider : AuthenticationStateProvider
{
    private readonly ClaimsPrincipal _principal;
    private readonly TaskCompletionSource<AuthenticationState> _gate =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _blocking;

    public GatedAuthenticationStateProvider(ClaimsPrincipal principal) => _principal = principal;

    public void ArmBlocking() => _blocking = true;

    public void Release() => _gate.TrySetResult(new AuthenticationState(_principal));

    public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
        _blocking ? _gate.Task : Task.FromResult(new AuthenticationState(_principal));
}