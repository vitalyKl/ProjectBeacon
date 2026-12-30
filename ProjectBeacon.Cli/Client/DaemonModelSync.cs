namespace ProjectBeacon.Cli.Client;

using System.Net.Http.Json;
using ProjectBeacon.Cli.Client.ModelSwapping;
using ProjectBeacon.Infrastructure.ModelRuntime;

internal interface IDaemonModelSync
{
    Task SyncAsync(WorkstationSettings settings, CancellationToken ct);
    async Task<bool> SyncAndVerifyLocalModelAsync(WorkstationSettings settings, string runtimeKey, CancellationToken ct)
    {
        await SyncAsync(settings, ct);
        return true;
    }
    async Task<bool> TrySyncAsync(WorkstationSettings settings, CancellationToken ct)
    {
        await SyncAsync(settings, ct);
        return true;
    }
    Task RunLockedAsync(Func<Task> action, CancellationToken ct);
    Task RunModelTaskAsync(
        ModelResidencyPolicy residency,
        ModelWorkPriority priority,
        Func<IModelTaskLease, Task> action,
        CancellationToken ct)
        => action(NoopModelTaskLease.Instance);
    Task RunModelRequestAsync(ModelResidencyPolicy residency, Func<Task> action, CancellationToken ct)
        => residency is ModelResidencyPolicy.Resident or ModelResidencyPolicy.Attached
            ? action()
            : RunLockedAsync(action, ct);
    Task RunModelRequestAsync(Func<ModelResidencyPolicy> getResidency, Func<Task> action, CancellationToken ct)
        => RunModelRequestAsync(getResidency(), action, ct);
    Task ReloadAsync(CancellationToken ct);
    Task UnloadAsync(CancellationToken ct);
    Task SyncNowAsync(CancellationToken ct);
    void Release();
}

internal sealed class DaemonModelSync : IDaemonModelSync
{
    private readonly HttpClient _http;
    private readonly ClientModelRuntime _modelRuntime;
    private readonly Func<WorkstationSettings> _loadSettings;
    private readonly IDaemonRuntimeState _state;
    private readonly ModelExecutionScheduler _scheduler;

    public DaemonModelSync(DaemonDependencies deps, IDaemonRuntimeState state)
    {
        _http = deps.Http;
        _modelRuntime = deps.ModelRuntime;
        _loadSettings = deps.LoadSettings;
        _state = state;
        _scheduler = new ModelExecutionScheduler(deps.Metrics);
    }

    public Task SyncAsync(WorkstationSettings settings, CancellationToken ct) =>
        RunLockedAsync(async () => { await SyncCoreAsync(settings, null, ct); }, ct);

    public async Task<bool> SyncAndVerifyLocalModelAsync(
        WorkstationSettings settings, string runtimeKey, CancellationToken ct)
    {
        var synchronized = false;
        await RunLockedAsync(async () =>
        {
            synchronized = await SyncCoreAsync(settings, runtimeKey, ct);
        }, ct);
        return synchronized;
    }

    public Task<bool> TrySyncAsync(WorkstationSettings settings, CancellationToken ct) =>
        _scheduler.TryRunMaintenanceAsync(async () => { await SyncCoreAsync(settings, null, ct); }, ct);

    private async Task<bool> SyncCoreAsync(WorkstationSettings settings, string? requiredRuntimeKey, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync("/v1/devices/me/llamaswap-config", ct);
            if (!response.IsSuccessStatusCode)
            {
                _state.Log($"model runtime sync failed (HTTP {(int)response.StatusCode}).");
                return false;
            }
            var config = await response.Content.ReadFromJsonAsync<WorkstationDaemon.ModelRuntimeConfigWire>(DaemonJson.Json, ct);
            if (config is null)
            {
                _state.Log("model runtime sync failed: control plane returned an empty configuration.");
                return false;
            }
            var port = settings.ModelRuntimePort > 0 ? settings.ModelRuntimePort : config.Port;
            _modelRuntime.ConcurrentPortBase = settings.ConcurrentPortBase > 0 ? settings.ConcurrentPortBase : 9000;
            await _modelRuntime.TickAsync(ToRuntimeSpecs(config.Models ?? []), port, ct);
            _state.Publish(s => s with { ModelRuntime = _modelRuntime.Status });

            if (!string.IsNullOrWhiteSpace(requiredRuntimeKey))
            {
                try
                {
                    _modelRuntime.ResolveLocalModel(requiredRuntimeKey);
                }
                catch (InvalidOperationException ex)
                {
                    _state.Log($"selected local model runtime key '{requiredRuntimeKey}' is unavailable after sync: {ex.Message}");
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _state.Log($"model runtime sync: {ex.Message}");
            return false;
        }
    }

    public Task RunLockedAsync(Func<Task> action, CancellationToken ct)
        => _scheduler.RunMaintenanceAsync(action, ct);

    public Task RunModelTaskAsync(
        ModelResidencyPolicy residency,
        ModelWorkPriority priority,
        Func<IModelTaskLease, Task> action,
        CancellationToken ct)
        => _scheduler.RunModelTaskAsync(residency, priority, action, ct);

    public Task RunModelRequestAsync(ModelResidencyPolicy residency, Func<Task> action, CancellationToken ct)
        => _scheduler.RunModelRequestAsync(residency, action, ct);
    public Task RunModelRequestAsync(Func<ModelResidencyPolicy> getResidency, Func<Task> action, CancellationToken ct)
        => _scheduler.RunModelRequestAsync(getResidency, action, ct);

    public Task ReloadAsync(CancellationToken ct) =>
        RunLockedAsync(() => _modelRuntime.ReloadAsync(ct), ct);

    public Task UnloadAsync(CancellationToken ct) =>
        RunLockedAsync(() => _modelRuntime.UnloadAsync(ct), ct);

    public Task SyncNowAsync(CancellationToken ct) => SyncAsync(_loadSettings(), ct);

    public void Release() { }

    /// <summary>
    /// Maps the structured wire entries onto the unified runtime spec. The legacy boolean split
    /// lives in <see cref="RuntimeModelSpec.FromLegacy"/>; the wire never carries the YAML shape.
    /// </summary>
    internal static IReadOnlyList<RuntimeModelSpec> ToRuntimeSpecs(IReadOnlyList<WorkstationDaemon.DeviceModelConfigWire> models) =>
        models.Select(m =>
        {
            var runtimeKey = string.IsNullOrWhiteSpace(m.RuntimeKey) ? m.Name : m.RuntimeKey.Trim();
            return RuntimeModelSpec.FromLegacy(new ModelSpec(
                runtimeKey,
                m.LaunchCommand,
                m.ContextSize,
                m.Ttl,
                m.ExtraFlags,
                m.Concurrent), ParseEngine(m.Engine)) with
            {
                ModelName = string.IsNullOrWhiteSpace(m.Name) ? runtimeKey : m.Name.Trim()
            };
        }).ToList();

    /// <summary>
    /// Maps the wire engine key onto the runtime adapter selector. An absent or unknown key is
    /// llama.cpp: the legacy engine is the only safe default for pre-stage-6 control planes.
    /// </summary>
    internal static RuntimeEngine ParseEngine(string? engine) => engine switch
    {
        "basalt" => RuntimeEngine.Basalt,
        "strata" => RuntimeEngine.Strata,
        _ => RuntimeEngine.LlamaCpp
    };
}
