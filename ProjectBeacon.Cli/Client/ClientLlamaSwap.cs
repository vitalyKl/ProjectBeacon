namespace ProjectBeacon.Cli.Client;

using System.Text.Json;
using Application.Runtime;
using ModelSwapping;
using ProjectBeacon.Infrastructure.LlamaSwap;
/// <summary>
/// Starts local model processes on this machine. The device runtime consumes structured model
/// configuration from control-plane sync; the legacy YAML shape is parsed only as a fallback.
/// </summary>
public sealed partial class ClientLlamaSwap : IAsyncDisposable
{
    private readonly HttpClient _http;

    public ClientLlamaSwap()
    {
        _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    }

    internal ClientLlamaSwap(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }
    private int _port = 8080;
    private DateTime? _lastSwap;
    private string? _lastLoaded;

    public LlamaSwapStatusDto Status { get; private set; } =
        new(false, false, null, null, null, "The local model runtime is not started on this device.");

    public int Port => _port;

    /// <summary>Returns a static warning when configured llama-server commands omit tool-call template support.</summary>
    internal string? NativeToolCallingWarning()
    {
        if (_ownLastSpecs is null)
            return null;

        var missing = _ownLastSpecs
            .Where(model => LlamaSwapConfigGenerator.IsLlamaServerCommand(model.LaunchCommand)
                && !LlamaSwapConfigGenerator.HasJinjaEnabled(model.LaunchCommand))
            .Select(model => model.Name)
            .ToArray();
        return missing.Length == 0
            ? null
            : $"Local model command(s) {string.Join(", ", missing)} do not include --jinja. llama-server needs --jinja and a tool-capable chat template for native tool calls.";
    }

    internal int StartCount { get; private set; }
    internal bool SkipRealProcess { get; set; }
    internal Func<int, int>? PortHolderProbe { get; set; }
    internal Func<string, int, RuntimeModelSpec, IModelBackend>? BackendFactory { get; set; }
    internal int ConcurrentPortBase { get; set; } = 9000;
    private readonly Dictionary<string, IModelBackend> _own = new();
    private readonly SwapGroupCoordinator _coordinator = new();
    internal IVramChecker VramChecker { get; set; } = new NoopVramChecker();
    internal LlamaServerBackend? OwnBackend(string name) => _own.TryGetValue(name, out var backend) ? backend as LlamaServerBackend : null;
    internal Action<string>? Log { get; set; }
    private IReadOnlyList<RuntimeModelSpec>? _ownLastSpecs;
    private string? _desiredSwapModel;
    private readonly object _usageSync = new();
    private readonly Dictionary<string, DateTimeOffset> _lastUsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _evicted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Test seam for the idle-TTL and eviction clock.</summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Records one use of a model for the idle TTL and the eviction priority. Touching a model
    /// also clears its sticky eviction mark, so the next demand-driven tick reloads it.
    /// </summary>
    internal void TouchModel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        var key = name.Trim();
        lock (_usageSync)
        {
            _lastUsed[key] = UtcNow();
            _evicted.Remove(key);
        }
    }

    /// <summary>
    /// Drives the in-process runtime from structured model configuration. The YAML shape is
    /// never parsed on this path; the legacy string overload remains for pre-structured servers.
    /// </summary>
    internal Task TickAsync(IReadOnlyList<RuntimeModelSpec> models, int port, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(models);
        _ownLastSpecs = models;
        return TickCoreAsync(models, port, ct);
    }

    /// <summary>
    /// Drives the in-process runtime from the legacy YAML shape. Kept as a fallback for control
    /// planes that predate structured model delivery.
    /// </summary>
    public Task TickAsync(string yaml, int port, CancellationToken ct) => TickOwnAsync(yaml, port, ct);

    public async Task ReloadAsync(CancellationToken ct)
    {
        await StopOwnBackendsAsync(ct);
        _own.Clear();
        lock (_usageSync) _evicted.Clear();
        if (_ownLastSpecs is null)
        {
            Status = new LlamaSwapStatusDto(false, false, null, null, null, null);
            return;
        }
        await TickCoreAsync(_ownLastSpecs, _port, ct);
    }

    public async Task UnloadAsync(CancellationToken ct)
    {
        await StopOwnBackendsAsync(ct);
        _own.Clear();
        _lastLoaded = null;
        _desiredSwapModel = null;
        lock (_usageSync)
        {
            _evicted.Clear();
            _lastUsed.Clear();
        }
        Status = new LlamaSwapStatusDto(false, false, null, null, null, null);
    }

    public object StatusWire() => new
    {
        available = Status.Available,
        healthy = Status.Healthy,
        loadedModel = Status.LoadedModel,
        loadedModels = Status.LoadedModels?.Select(m => new { name = m.Name, state = m.State }).ToList(),
        memory = Status.Memory,
        lastSwap = Status.LastSwap,
        error = Status.Error
    };

    private readonly object _contextWindowCacheSync = new();
    private readonly Dictionary<string, int> _contextWindowCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the context window a running llama-server actually allocated (<c>/props</c> n_ctx).
    /// Cached per model+endpoint and invalidated when the loaded model set changes, so a swap
    /// can never serve a stale window. Returns null when the server is unreachable or reports no
    /// window; callers fall back to the configured limit.
    /// </summary>
    internal async Task<int?> ProbeContextWindowAsync(string model, string baseUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return null;

        var cacheKey = $"{model.Trim()}|{baseUrl.TrimEnd('/')}";
        lock (_contextWindowCacheSync)
        {
            if (_contextWindowCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        try
        {
            var root = baseUrl.TrimEnd('/');
            if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                root = root[..^3];

            var contextWindow = ParseContextWindow(await _http.GetStringAsync($"{root}/props", ct));
            if (contextWindow is > 0)
            {
                lock (_contextWindowCacheSync)
                    _contextWindowCache[cacheKey] = contextWindow.Value;
                return contextWindow;
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The probe is best effort: a missing /props (cold server) must never break the
            // turn that needs the window estimate.
        }

        return null;
    }

    internal static int? ParseContextWindow(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("n_ctx", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var parsed)
                && parsed > 0
                    ? parsed
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal void InvalidateContextWindowCache()
    {
        lock (_contextWindowCacheSync)
            _contextWindowCache.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var backend in _own.Values)
        {
            try { await backend.StopAsync(cts.Token); } catch { }
            backend.Dispose();
            _coordinator.Deactivate(backend.Name);
        }
        _coordinator.UnregisterAll();
        _own.Clear();
        _http.Dispose();
    }
}