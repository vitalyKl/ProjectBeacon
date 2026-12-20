namespace ProjectBeacon.Cli.Client;

using System.Net.Http.Headers;

/// <summary>
/// Immutable control plane endpoint snapshot: the base URL plus the device token.
/// </summary>
public sealed record DaemonConnection(Uri BaseAddress, string? Token);

/// <summary>
/// Thread-safe holder for the current control plane snapshot. A connection change swaps the
/// whole record at once, so every reader observes the URL and the token of the same generation.
/// </summary>
public sealed class DaemonConnectionHolder
{
    private readonly object _sync = new();
    private DaemonConnection _current;

    public DaemonConnectionHolder(Uri baseAddress, string? token) => _current = new DaemonConnection(baseAddress, token);

    public DaemonConnection Snapshot => Volatile.Read(ref _current);

    public void SetBaseAddress(Uri baseAddress)
    {
        lock (_sync)
        {
            _current = _current with { BaseAddress = baseAddress };
        }
    }

    public void SetToken(string token)
    {
        lock (_sync)
        {
            _current = _current with { Token = token };
        }
    }

    public void Set(Uri baseAddress, string token)
    {
        lock (_sync)
        {
            _current = _current with { BaseAddress = baseAddress, Token = token };
        }
    }
}

/// <summary>
/// Stamps control plane requests with one atomic snapshot: a request resolved against the
/// client's original control plane address is rebased onto the snapshot URL and, when the caller
/// did not set one, receives the snapshot's bearer token at request level. Absolute third-party
/// URLs (provider probes, model endpoints) pass through untouched. This keeps the shared
/// HttpClient's locked properties unmodified after its first request and guarantees that no
/// request can mix two connection generations, even while cycles are running.
/// </summary>
internal sealed class DaemonConnectionHandler : DelegatingHandler
{
    private readonly DaemonConnectionHolder _holder;
    private readonly string _controlPlaneAuthority;

    public DaemonConnectionHandler(DaemonConnectionHolder holder)
    {
        _holder = holder;
        // The authority the client was created with: requests resolved against the client's
        // BaseAddress carry it and belong to the control plane; anything else is an absolute
        // third-party URL and must pass through untouched. Capture before any connection change.
        _controlPlaneAuthority = holder.Snapshot.BaseAddress.Authority;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var snapshot = _holder.Snapshot;
        if (request.RequestUri is not null
            && string.Equals(request.RequestUri.Authority, _controlPlaneAuthority, StringComparison.OrdinalIgnoreCase))
        {
            // .NET Uri-combination semantics of HttpClient.BaseAddress: a root-absolute route
            // replaces the base path, so a path-bearing snapshot URL can neither double nor drop
            // route segments compared with the pre-handler resolution.
            request.RequestUri = new Uri(snapshot.BaseAddress, request.RequestUri.PathAndQuery);
            // A per-request Authorization (a short-lived harness or provider token) wins over the
            // snapshot; only requests without one receive the device token.
            if (snapshot.Token is { Length: > 0 } token && request.Headers.Authorization is null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return base.SendAsync(request, cancellationToken);
    }
}