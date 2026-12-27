namespace ProjectBeacon.Domain.Enums;

/// <summary>
/// Shared vocabulary for the model backend types: which types are local engine processes and
/// the stable engine key the device wire carries (TZ §7.4, §7.5).
/// </summary>
public static class ModelBackendTypeExtensions
{
    /// <summary>True when the backend runs as a local model process managed by the workstation runtime.</summary>
    public static bool IsLocalEngine(this ModelBackendType backendType) =>
        backendType is ModelBackendType.LlamaCpp or ModelBackendType.Basalt or ModelBackendType.Strata;

    /// <summary>The engine key sent on the device model wire; unknown types fall back to the llama.cpp key.</summary>
    public static string EngineKey(this ModelBackendType backendType) => backendType switch
    {
        ModelBackendType.Basalt => "basalt",
        ModelBackendType.Strata => "strata",
        _ => "llama.cpp"
    };
}