namespace ProjectBeacon.Cli.Client.AgentHarness;

using ProjectBeacon.Application.Runtime;

/// <summary>
/// Workstation runtime contract for runtimes that execute Beacon-scoped tools and own per-session
/// managed processes. Implementations must preserve the authorization and cleanup guarantees of
/// the Beacon tool executor.
/// </summary>
internal interface IBeaconAgentRuntime : IAgentRuntime, IAgentRuntimeCapabilities, IAgentHarnessTelemetry
{
    string RuntimeId { get; }
    string RuntimeVersion { get; }

    Task StopServicesAsync(string sessionId, CancellationToken ct = default);
}
