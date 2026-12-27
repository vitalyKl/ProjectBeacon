namespace ProjectBeacon.Cli.Client;

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Application.Runtime;
using ModelSwapping;
using ProjectBeacon.Infrastructure.LlamaSwap;
/// <summary>
/// Starts the model process on this machine. UseOwnSwapper runs llama-server in-process. Otherwise this launches external llama-swap and rewrites its config when the catalog changes.
/// </summary>
public sealed partial class ClientLlamaSwap : IAsyncDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private Process? _process;
    private string _lastHash = "";
    private string? _lastBin;
    private int _port = 8080;
    private DateTime? _lastSwap;
    private string? _lastLoaded;
    private bool _runningFake;

    public LlamaSwapStatusDto Status { get; private set; } =
        new(false, false, null, null, null, "llama-swap is not started on this device.");

    public int Port => _port;

    /// <summary>Returns a static warning when configured llama-server commands omit tool-call template support.</summary>
    internal string? NativeToolCallingWarning()
    {
        IReadOnlyList<RuntimeModelSpec> models;
        if (_ownLastSpecs is not null)
        {
            models = _ownLastSpecs;
        }
        else
        {
            string yaml;
            try
            {
                if (!File.Exists(ConfigFile))
                    return null;
                yaml = File.ReadAllText(ConfigFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"Could not inspect the local llama-swap configuration: {ex.Message}";
            }

            if (string.IsNullOrWhiteSpace(yaml))
                return null;

            try { models = LlamaSwapConfigParser.Parse(yaml).Select(RuntimeModelSpec.FromLegacy).ToList(); }
            catch (Exception ex) when (ex is FormatException or InvalidDataException)
            {
                return "The local llama-swap configuration could not be parsed; native tool calling may not work.";
            }
        }

        var missing = models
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
    internal string ConfigFile { get; set; } = ConfigPath;
    internal bool UseOwnSwapper { get; set; }
    internal int ConcurrentPortBase { get; set; } = 9000;
    private readonly Dictionary<string, IModelBackend> _own = new();
    private readonly SwapGroupCoordinator _coordinator = new();
    internal IVramChecker VramChecker { get; set; } = new NoopVramChecker();
    internal LlamaServerBackend? OwnBackend(string name) => _own.TryGetValue(name, out var backend) ? backend as LlamaServerBackend : null;
    internal Action<string>? Log { get; set; }
    private IReadOnlyList<RuntimeModelSpec>? _ownLastSpecs;
    private string? _desiredSwapModel;
    private int _externalCrashes;
    private int _portBusyHolder;
    private int _lastBusyHolderLogged;
    private const int MaxExternalCrashes = 5;

    public static string ConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ProjectBeacon", "llama-swap", "config.yaml");

    internal static bool ShouldRestart(
        string hash, string lastHash, int port, int lastPort, string? bin, string? lastBin, bool running) =>
        !running
        || !string.Equals(hash, lastHash, StringComparison.Ordinal)
        || port != lastPort
        || !string.Equals(bin, lastBin, StringComparison.OrdinalIgnoreCase);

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

    public async Task TickAsync(string yaml, int port, string? binPath, CancellationToken ct)
    {
        if (UseOwnSwapper)
        {
            await TickOwnAsync(yaml, port, ct);
            return;
        }

        var nextPort = port <= 0 ? 8080 : port;
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(yaml)));
        if (hash != _lastHash)
        {
            var dir = Path.GetDirectoryName(ConfigFile)!;
            Directory.CreateDirectory(dir);
            var tmp = ConfigFile + ".tmp";
            await File.WriteAllTextAsync(tmp, yaml, ct);
            File.Move(tmp, ConfigFile, overwrite: true);
        }

        var bin = binPath;
        if (string.IsNullOrWhiteSpace(bin) && !SkipRealProcess)
            bin = WorkstationProbe.Which("llama-swap") ?? WorkstationProbe.Which("llama-swap.exe");
        if (string.IsNullOrWhiteSpace(bin) && !SkipRealProcess)
        {
            await KillProcessAsync();
            _lastHash = hash;
            _port = nextPort;
            _lastBin = null;
            _externalCrashes = 0;
            Status = new LlamaSwapStatusDto(false, false, null, null, null, "llama-swap binary not found on this device.");
            return;
        }

        if (ShouldRestart(hash, _lastHash, nextPort, _port, bin, _lastBin, IsRunning))
        {
            var crashed = _lastBin is not null
                && !IsRunning
                && string.Equals(hash, _lastHash, StringComparison.Ordinal)
                && nextPort == _port
                && string.Equals(bin, _lastBin, StringComparison.OrdinalIgnoreCase);
            if (crashed)
            {
                if (_externalCrashes >= MaxExternalCrashes)
                {
                    Status = new LlamaSwapStatusDto(false, false, null, null, _lastSwap, $"llama-swap restart limit ({MaxExternalCrashes}).");
                    return;
                }
                _externalCrashes++;
            }
            else
                _externalCrashes = 0;
            await KillProcessAsync();
        }

        _lastHash = hash;
        _port = nextPort;
        _lastBin = bin;
        var launched = EnsureProcess(bin);
        if (!launched)
        {
            if (!Status.Healthy)
                Status = new LlamaSwapStatusDto(true, false, null, null, _lastSwap, PortBusyMessage());
            return;
        }

        await PollAsync(ct);
    }

    public async Task ReloadAsync(CancellationToken ct)
    {
        if (UseOwnSwapper)
        {
            await StopOwnBackendsAsync(ct);
            _own.Clear();
            if (_ownLastSpecs is null)
            {
                Status = new LlamaSwapStatusDto(false, false, null, null, null, null);
                return;
            }
            await TickCoreAsync(_ownLastSpecs, _port, ct);
            return;
        }

        _externalCrashes = 0;
        await KillProcessAsync();
        if (string.IsNullOrWhiteSpace(_lastBin))
        {
            Status = new LlamaSwapStatusDto(false, false, null, null, null, "llama-swap binary not found on this device.");
            return;
        }
        var launched = EnsureProcess(_lastBin);
        if (!launched)
        {
            if (!Status.Healthy)
                Status = new LlamaSwapStatusDto(true, false, null, null, _lastSwap, PortBusyMessage());
            return;
        }

        await PollAsync(ct);
    }

    public async Task UnloadAsync(CancellationToken ct)
    {
        if (UseOwnSwapper)
        {
            await StopOwnBackendsAsync(ct);
            _own.Clear();
            _lastLoaded = null;
            Status = new LlamaSwapStatusDto(false, false, null, null, null, null);
            return;
        }

        try
        {
            using var response = await _http.PostAsync($"http://127.0.0.1:{_port}/api/models/unload", null, ct);
            await PollAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"unload {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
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

    private bool IsRunning => SkipRealProcess ? _runningFake : _process is { HasExited: false };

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
            // The probe is best effort: a missing /props (external llama-swap, cold server) must
            // never break the turn that needs the window estimate.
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

    private string PortBusyMessage() =>
        _portBusyHolder > 0
            ? $"port {_port} is in use by another process (pid {_portBusyHolder}); llama-swap cannot start. Stop that process or change the port."
            : $"port {_port} is in use by another process; llama-swap cannot start. Stop that process or change the port.";

    private bool EnsureProcess(string? bin)
    {
        if (IsRunning)
            return true;
        if (SkipRealProcess)
        {
            _runningFake = true;
            StartCount++;
            Status = new LlamaSwapStatusDto(true, true, null, null, null, null);
            return true;
        }
        var holder = PortHolderProbe is { } probe ? probe(_port) : ProcessControl.FindListeningPortPid(_port);
        if (holder > 0)
        {
            _portBusyHolder = holder;
            if (_portBusyHolder != _lastBusyHolderLogged)
            {
                _lastBusyHolderLogged = _portBusyHolder;
                Log?.Invoke($"llama-swap: port {_port} is already in use by pid {holder}; not launching llama-swap");
            }
            Status = new LlamaSwapStatusDto(true, false, null, null, null, PortBusyMessage());
            return false;
        }
        _portBusyHolder = 0;
        _lastBusyHolderLogged = 0;
        StartCount++;
        var psi = new ProcessStartInfo
        {
            FileName = bin!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-config");
        psi.ArgumentList.Add(ConfigFile);
        psi.ArgumentList.Add("-listen");
        psi.ArgumentList.Add($"127.0.0.1:{_port}");
        var launched = ProcessRunner.TryStart(psi);
        if (launched.Error == ProcessLaunchError.NotStarted)
        {
            Status = new LlamaSwapStatusDto(false, false, null, null, null, "llama-swap failed to start.");
            return true;
        }
        if (launched.Error == ProcessLaunchError.StartThrew)
        {
            Status = new LlamaSwapStatusDto(false, false, null, null, null, $"llama-swap failed to start: {launched.ExceptionMessage}");
            return true;
        }
        if (launched.Error == ProcessLaunchError.Drain)
        {
            Status = new LlamaSwapStatusDto(false, false, null, null, null, "llama-swap failed to drain output.");
            return true;
        }
        _process = launched.Process;
        return true;
    }

    private async Task KillProcessAsync()
    {
        if (SkipRealProcess)
        {
            _runningFake = false;
            return;
        }
        var process = _process;
        _process = null;
        if (process is null)
            return;
        await ProcessControl.KillAsync(process);
        InvalidateContextWindowCache();
        try { process.Dispose(); } catch { }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        if (SkipRealProcess)
        {
            Status = new LlamaSwapStatusDto(true, true, null, null, null, null);
            return;
        }
        try
        {
            using var health = await _http.GetAsync($"http://127.0.0.1:{_port}/health", ct);
            if (!health.IsSuccessStatusCode)
            {
                Status = new LlamaSwapStatusDto(true, false, null, null, _lastSwap, $"/health {(int)health.StatusCode}");
                return;
            }
            var loaded = await FetchLoadedAsync(ct);
            var joined = loaded.Count > 0 ? string.Join(", ", loaded.Select(m => m.Name)) : null;
            if (joined is not null && joined != _lastLoaded)
            {
                _lastSwap = DateTime.UtcNow;
                InvalidateContextWindowCache();
            }
            _lastLoaded = joined;
            _externalCrashes = 0;
            Status = new LlamaSwapStatusDto(true, true, joined, await FetchMemoryAsync(ct), _lastSwap, null, loaded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Status = new LlamaSwapStatusDto(true, false, null, null, _lastSwap, $"llama-swap not reachable: {ex.Message}");
        }
    }

    private async Task<IReadOnlyList<LoadedModelStatus>> FetchLoadedAsync(CancellationToken ct)
    {
        try
        {
            var json = await _http.GetStringAsync($"http://127.0.0.1:{_port}/running", ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("running", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];
            var names = new List<LoadedModelStatus>();
            foreach (var element in arr.EnumerateArray())
            {
                var state = element.TryGetProperty("state", out var s) ? s.GetString() : null;
                if (state is not ("ready" or "starting" or "loaded" or "loading"))
                    continue;
                var model = element.TryGetProperty("model", out var m) ? m.GetString() : null;
                if (!string.IsNullOrWhiteSpace(model))
                    names.Add(new LoadedModelStatus(model!, state!));
            }
            return names;
        }
        catch
        {
            return [];
        }
    }

    private async Task<string?> FetchMemoryAsync(CancellationToken ct)
    {
        try
        {
            var response = await _http.GetAsync($"http://127.0.0.1:{_port}/metrics", ct);
            if (!response.IsSuccessStatusCode)
                return null;
            var text = await response.Content.ReadAsStringAsync(ct);
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                    continue;
                var idx = trimmed.LastIndexOf(' ');
                if (idx <= 0)
                    continue;
                var namePart = trimmed[..idx];
                var brace = namePart.IndexOf('{');
                var name = (brace < 0 ? namePart : namePart[..brace]).Trim();
                if (!Regex.IsMatch(name, "(?i)memory|vram|rss|resident"))
                    continue;
                return HostLoadSampler.FormatMemory(trimmed[(idx + 1)..].Trim());
            }
        }
        catch
        {
        }
        return null;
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
        await KillProcessAsync();
        _http.Dispose();
    }
}