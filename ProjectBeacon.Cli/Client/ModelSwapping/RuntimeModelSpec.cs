namespace ProjectBeacon.Cli.Client.ModelSwapping;

using ProjectBeacon.Infrastructure.ModelRuntime;

/// <summary>
/// Residency semantics of a managed local model (TZ §8.2). Residency and the concurrency
/// count are separate settings; the legacy single boolean is split by
/// <see cref="RuntimeModelSpec.FromLegacy"/>.
/// </summary>
public enum ModelResidencyPolicy
{
    /// <summary>Owns its resource group exclusively; competing residents must free the group first.</summary>
    Exclusive,

    /// <summary>Stays loaded while resources allow and the operator does not unload it explicitly.</summary>
    Resident,

    /// <summary>Loads on demand and may unload after an idle TTL.</summary>
    OnDemand,

    /// <summary>Externally managed process: Beacon routes requests within allowed limits and never stops it.</summary>
    Attached
}

/// <summary>
/// Which local engine binary serves a model (TZ §7.3). The device wire engine key maps here;
/// unknown or absent keys fall back to llama.cpp so pre-stage-6 control planes keep working.
/// </summary>
public enum RuntimeEngine
{
    LlamaCpp,
    Basalt,
    Strata
}

/// <summary>
/// The internal unified model specification for the local runtime lifecycle (TZ §7.3). Backends
/// and the scheduler consume this contract only.
/// </summary>
/// <param name="Name">Model identity used by the swapper and status surfaces.</param>
/// <param name="LaunchCommand">Prebuilt server command line for this model.</param>
/// <param name="ContextSize">Context window configured for the model.</param>
/// <param name="TtlSeconds">Idle TTL carried from the catalog row; 0 keeps it unset.</param>
/// <param name="ExtraFlags">Additional server flags carried by the catalog row.</param>
/// <param name="Residency">Residency policy of the model.</param>
/// <param name="MaxConcurrentRequests">Explicit simultaneous-request limit; null means no explicit limit.</param>
/// <param name="Engine">The local engine that serves this model; selects the runtime adapter.</param>
public sealed record RuntimeModelSpec(
    string Name,
    string LaunchCommand,
    int ContextSize,
    int TtlSeconds,
    IReadOnlyList<string> ExtraFlags,
    ModelResidencyPolicy Residency = ModelResidencyPolicy.Exclusive,
    int? MaxConcurrentRequests = null,
    RuntimeEngine Engine = RuntimeEngine.LlamaCpp)
{
    /// <summary>Provider-facing alias. Name is the engine-qualified lifecycle key.</summary>
    public string ModelName { get; init; } = Name;
    /// <summary>
    /// Maps a legacy catalog row: the concurrent flag meant the resident group and every other
    /// row was swap-exclusive. A nonzero TTL arms idle eviction for the row; the ambiguity of
    /// the boolean is split into an explicit policy and count.
    /// </summary>
    public static RuntimeModelSpec FromLegacy(ModelSpec spec, RuntimeEngine engine = RuntimeEngine.LlamaCpp) => new(
        spec.Name,
        spec.LaunchCommand,
        spec.ContextSize,
        spec.Ttl,
        spec.ExtraFlags,
        spec.Concurrent ? ModelResidencyPolicy.Resident : ModelResidencyPolicy.Exclusive,
        spec.Concurrent ? null : 1,
        engine);
}