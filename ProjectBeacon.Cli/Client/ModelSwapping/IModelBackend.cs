namespace ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// One locally-running inference model. The client-side runtime owns these backends directly.
/// Implementations read the unified <see cref="RuntimeModelSpec"/>, never the raw YAML.
/// </summary>
public interface IModelBackend : IDisposable
{
    string Name { get; }
    int Endpoint { get; }
    BackendState State { get; }
    string? Error { get; }

    long WorkingSetMb { get; }

    long ActualVramMb { get; }

    long EstimatedVramMb { get; }

    long VramFootprintMb { get; }

    Task StartAsync(RuntimeModelSpec spec, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task<bool> HealthCheckAsync(CancellationToken ct);
}
