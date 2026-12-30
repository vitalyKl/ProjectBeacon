namespace ProjectBeacon.Cli.Client;

using System.Net.Http.Headers;
using Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.AgentHarness;
using ProjectBeacon.Cli.Client.ModelSwapping;
/// <summary>
/// Long-polls device commands and heartbeats the control plane. Dispatches only WorkstationCommandKind values. An unknown kind throws.
/// </summary>
public sealed class WorkstationDaemon : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ClientModelRuntime _modelRuntime;
    private readonly DaemonTiming _timing;
    private readonly IDaemonRuntimeState _state;
    private readonly IDaemonAgentRuntimeGate _gate;
    private readonly IDaemonModelSync _modelSync;
    private readonly IDaemonCommandExecutor _executor;
    private readonly IReadOnlyList<IDaemonLoop> _loops;
    private readonly ServiceProvider _services;
    private readonly DaemonConnectionHolder _connection;
    private readonly bool _connectionIsFallback;

    public WorkstationDaemon(
        HttpClient http,
        ClientModelRuntime modelRuntime,
        Func<WorkstationSettings>? loadSettings = null,
        Action<string>? log = null,
        TimeProvider? timeProvider = null,
        DaemonConnectionHolder? connection = null)
    {
        _http = http;
        _modelRuntime = modelRuntime;
        _timing = new DaemonTiming(timeProvider);
        _state = new DaemonRuntimeState(http.BaseAddress?.ToString().TrimEnd('/') ?? "", log, _shutdown.Cancel);
        // The connection snapshot is the single source of truth for the control plane URL and
        // the device token. When the caller wired a DaemonConnectionHandler into the client, the
        // handler stamps every request from this snapshot, so a connection change can never be
        // observed half-applied and the locked HttpClient properties are never touched again.
        _connection = connection
            ?? new DaemonConnectionHolder(
                http.BaseAddress ?? new Uri("http://localhost/"),
                http.DefaultRequestHeaders.Authorization?.Parameter);
        _connectionIsFallback = connection is null;
        _modelRuntime.Log = message => _state.Log(message);
        var metrics = new RuntimeMetricsCollector();
        _modelRuntime.Metrics = metrics;
        var settingsLoader = loadSettings ?? (() => WorkstationSettings.Load());
        string selectedRuntime;
        string? settingsError = null;
        try
        {
            selectedRuntime = WorkstationSettings.NormalizeAgentRuntime(settingsLoader().AgentRuntime);
        }
        catch (InvalidDataException ex)
        {
            // A corrupt settings file must not prevent the daemon from heartbeating.
            // Keep the safe Native runtime selected and report the settings error through
            // the normal runtime diagnostics path.
            selectedRuntime = "native";
            settingsError = ex.Message;
        }

        var useMafHarness = string.Equals(selectedRuntime, "maf", StringComparison.Ordinal);
        Func<IDaemonModelSync, IAgentRuntime> runtimeFactory = useMafHarness
            ? modelSync => new MafAgentRuntime(_http, modelRuntime, modelSync, settingsLoader, msg => _state.Log(msg), metrics: metrics)
            : modelSync => new NativeAgentRuntime(_http, modelRuntime, modelSync, settingsLoader, msg => _state.Log(msg), metrics: metrics);
        var deps = new DaemonDependencies(http, modelRuntime, settingsLoader, runtimeFactory, metrics);
        _services = DaemonServices.Build(deps, _timing, _state);
        _gate = _services.GetRequiredService<IDaemonAgentRuntimeGate>();
        _modelSync = _services.GetRequiredService<IDaemonModelSync>();
        if (settingsError is not null)
        {
            _gate.ReportUnavailable(settingsError);
            _state.Log($"agent runtime settings unavailable; falling back to native: {settingsError}");
        }
        else
        {
            _state.Log($"agent runtime selected: {selectedRuntime}");
        }
        _executor = _services.GetRequiredService<IDaemonCommandExecutor>();
        _loops = _services.GetServices<IDaemonLoop>().ToArray();
    }

    internal TimeSpan HeartbeatInterval
    {
        get => _timing.HeartbeatInterval;
        set => _timing.HeartbeatInterval = value;
    }

    internal TimeSpan CommandErrorDelay
    {
        get => _timing.CommandErrorDelay;
        set => _timing.CommandErrorDelay = value;
    }

    internal TimeSpan ErrorBackoffInterval
    {
        get => _timing.ErrorBackoffInterval;
        set => _timing.ErrorBackoffInterval = value;
    }

    internal Func<TimeSpan, CancellationToken, Task> DelayAsync
    {
        get => _timing.DelayAsync;
        set => _timing.DelayAsync = value;
    }

    internal TimeSpan ChatPollInterval
    {
        get => _timing.ChatPollInterval;
        set => _timing.ChatPollInterval = value;
    }

    internal TimeSpan ChatIdleTimeout
    {
        get => _timing.ChatIdleTimeout;
        set => _timing.ChatIdleTimeout = value;
    }

    internal TimeSpan ChatMaxDuration
    {
        get => _timing.ChatMaxDuration;
        set => _timing.ChatMaxDuration = value;
    }

    public DaemonStatus Snapshot => _state.Snapshot;

    public Task RunAsync(CancellationToken ct)
    {
        _state.Log($"connected to {_state.Snapshot.Url}");
        return RunLoopsAsync(ct);
    }

    private async Task RunLoopsAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await Task.WhenAll(_loops.Select(loop => loop.RunAsync(linked.Token)));
    }

    public Task ReloadModelAsync(CancellationToken ct) => _modelSync.ReloadAsync(ct);

    public Task UnloadModelAsync(CancellationToken ct) => _modelSync.UnloadAsync(ct);

    public Task SyncModelsNowAsync(CancellationToken ct) => _modelSync.SyncNowAsync(ct);

    /// <summary>
    /// Applies a new control plane URL and device token as one atomic snapshot swap. Requests
    /// already in flight keep the snapshot they were sent with; every later request observes both
    /// new values together, so a heartbeat can never carry the old token to the new control plane.
    /// </summary>
    public void SetConnection(string url, string token)
    {
        var trimmed = url.Trim().TrimEnd('/');
        _connection.Set(new Uri(trimmed + "/"), token);
        _state.Publish(s => s with { Url = trimmed, Connected = false, Error = null });
        _state.Log($"control plane {trimmed}; device token updated");
        WarnIfConnectionIsInert();
    }

    public void SetControlPlane(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        _connection.SetBaseAddress(new Uri(trimmed + "/"));
        _state.Publish(s => s with { Url = trimmed, Connected = false, Error = null });
        _state.Log($"control plane {trimmed}");
        WarnIfConnectionIsInert();
    }

    public void SetToken(string token)
    {
        _connection.SetToken(token);
        _state.Publish(s => s with { Connected = false, Error = null });
        _state.Log("device token updated");
        WarnIfConnectionIsInert();
    }

    private void WarnIfConnectionIsInert()
    {
        if (_connectionIsFallback)
            _state.Log("connection snapshot updated, but this daemon was built without a DaemonConnectionHandler; outgoing traffic still uses the HttpClient's own configuration");
    }

    internal Task<(bool Ok, string? Result, string? Error)> ExecuteAsync(CommandWire command, CancellationToken ct) =>
        _executor.ExecuteAsync(command, ct);

    public async ValueTask DisposeAsync()
    {
        // Dispose the runtime before its model process and locks: an active native turn may
        // still be streaming from a provider or coordinating a local model swap.
        _shutdown.Cancel();
        await _services.DisposeAsync();
        await _modelRuntime.DisposeAsync();
        _modelSync.Release();
        _gate.Release();
        _shutdown.Dispose();
    }

    /// <summary>
    /// JSON shape of one claimed device command: id, kind, payload, the project local root,
    /// and the claim generation (attempts + 1) to echo back in the completion.
    /// </summary>
    public sealed class CommandWire
    {
        public Guid Id { get; set; }
        public WorkstationCommandKind Kind { get; set; }
        public int Version { get; set; }
        public int Generation { get; set; }
        public Guid? ProjectId { get; set; }
        public string? PayloadJson { get; set; }
        public string? LocalRoot { get; set; }
    }

    /// <summary>
    /// Structured model config and port from GET /v1/devices/me/llamaswap-config.
    /// </summary>
    public sealed class ModelRuntimeConfigWire
    {
        public int Port { get; set; }
        public IReadOnlyList<DeviceModelConfigWire>? Models { get; set; }
    }

    /// <summary>One structured model entry as delivered by the control plane.</summary>
    public sealed class DeviceModelConfigWire
    {
        public string Name { get; set; } = "";
        public string LaunchCommand { get; set; } = "";
        public int ContextSize { get; set; }
        public int Ttl { get; set; }
        public IReadOnlyList<string> ExtraFlags { get; set; } = [];
        public bool Concurrent { get; set; }

        /// <summary>Engine key ("llama.cpp", "basalt", "strata"); absent or unknown reads as llama.cpp.</summary>
        public string Engine { get; set; } = "llama.cpp";
        /// <summary>Unique engine-qualified runtime identity. Older control planes omit it.</summary>
        public string? RuntimeKey { get; set; }
    }
}