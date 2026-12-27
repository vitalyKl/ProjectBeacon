namespace ProjectBeacon.Application.Runtime;

/// <summary>Name and state of one model loaded in the local model runtime.</summary>
public record LoadedModelStatus(string Name, string State);

/// <summary>One GPU sample attached to a host-load reading.</summary>
public record GpuLoadDto(
    string? Name,
    double? UtilizationPercent,
    long? MemoryUsedBytes,
    long? MemoryTotalBytes);

/// <summary>CPU, memory, and optional GPU sample from a host.</summary>
public record HostLoadDto(
    double? CpuPercent,
    long? RamUsedBytes,
    long? RamTotalBytes,
    GpuLoadDto? Gpu,
    DateTimeOffset? SampledAt);

/// <summary>Local model runtime availability, loaded models, and an optional host sample.</summary>
public record LlamaSwapStatusDto(
    bool Available,
    bool Healthy,
    string? LoadedModel,
    string? Memory,
    DateTime? LastSwap,
    string? Error,
    IReadOnlyList<LoadedModelStatus>? LoadedModels = null,
    HostLoadDto? Host = null,
    string? DeviceName = null);

/// <summary>Reads local model runtime status and asks it to reload or unload.</summary>
public interface ILlamaSwapProxy
{
    Task<LlamaSwapStatusDto> GetStatusAsync(CancellationToken ct = default);

    /// <summary>
    /// Reads one explicitly selected project runtime. Proxies that do not support
    /// workstation selection fail closed when a device is requested.
    /// </summary>
    Task<LlamaSwapStatusDto> GetStatusAsync(Guid? deviceId, CancellationToken ct = default) =>
        deviceId is null
            ? GetStatusAsync(ct)
            : Task.FromResult(new LlamaSwapStatusDto(
                false, false, null, null, null,
                "This runtime proxy does not support selecting a workstation."));

    Task<bool> ReloadAsync(CancellationToken ct = default);

    /// <summary>Reloads only the requested project runtime; unsupported proxies fail closed.</summary>
    Task<bool> ReloadAsync(Guid? deviceId, CancellationToken ct = default) =>
        deviceId is null ? ReloadAsync(ct) : Task.FromResult(false);

    Task<bool> UnloadAsync(CancellationToken ct = default);

    /// <summary>Unloads only the requested project runtime; unsupported proxies fail closed.</summary>
    Task<bool> UnloadAsync(Guid? deviceId, CancellationToken ct = default) =>
        deviceId is null ? UnloadAsync(ct) : Task.FromResult(false);
}

/// <summary>Proxy used when the supervisor is not running. Status is unavailable and reload and unload return false.</summary>
public sealed class UnavailableLlamaSwapProxy : ILlamaSwapProxy
{
    public Task<LlamaSwapStatusDto> GetStatusAsync(CancellationToken ct = default)
        => Task.FromResult(new LlamaSwapStatusDto(false, false, null, null, null, "The local model runtime is not available."));

    public Task<bool> ReloadAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task<bool> UnloadAsync(CancellationToken ct = default) => Task.FromResult(false);
}

/// <summary>One model entry used to build the model catalog.</summary>
public sealed record LlamaSwapModelBinding(
    string Name,
    string LaunchCommand,
    int ContextSize,
    int Ttl,
    IReadOnlyList<string> ExtraFlags,
    bool Concurrent = false);

/// <summary>Listening port plus builders for a model launch spec and catalog YAML.</summary>
public interface ILlamaSwapCatalog
{
    int Port { get; }

    /// <summary>
    /// Builds the processed launch command for one model. The llama.cpp engine gets the
    /// legacy normalization (chat-template flags, context size); other engines pass their
    /// command through untouched because the client-side adapter interprets it (TZ §7.4, §7.5).
    /// </summary>
    string BuildLaunchSpec(string name, string launchCommand, int contextSize, int ttl, IReadOnlyList<string> extraFlags, string engine = "llama.cpp");

    string GenerateYaml(IReadOnlyList<LlamaSwapModelBinding> models);
}
