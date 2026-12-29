namespace ProjectBeacon.Cli.Client;

using System.Net.Http.Json;
using Domain.Common;
using ProjectBeacon.Cli.Client.ModelSwapping;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class DaemonHeartbeatLoop : IDaemonLoop
{
    private readonly HttpClient _http;
    private readonly ClientModelRuntime _modelRuntime;
    private readonly Func<WorkstationSettings> _loadSettings;
    private readonly IDaemonModelSync _modelSync;
    private readonly IDaemonAgentRuntimeGate _gate;
    private readonly IDaemonRuntimeState _state;
    private readonly DaemonTiming _timing;
    private readonly RuntimeMetricsCollector _metrics;

    public DaemonHeartbeatLoop(
        DaemonDependencies deps,
        IDaemonModelSync modelSync,
        IDaemonAgentRuntimeGate gate,
        IDaemonRuntimeState state,
        DaemonTiming timing)
    {
        _http = deps.Http;
        _modelRuntime = deps.ModelRuntime;
        _loadSettings = deps.LoadSettings;
        _modelSync = modelSync;
        _gate = gate;
        _state = state;
        _timing = timing;
        _metrics = deps.Metrics;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                WorkstationSettings? settings;
                string? settingsError = null;
                try
                {
                    settings = _loadSettings();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Keep heartbeats flowing so the Web UI can show the unavailable runtime.
                    // A null workstationJson leaves the last successfully reported settings intact.
                    settings = null;
                    settingsError = ex.Message;
                    _state.Log($"workstation settings unavailable; skipping settings sync: {ex.Message}");
                }

                if (settings is not null)
                {
                    var synced = await _modelSync.TrySyncAsync(settings, ct);
                    if (!synced)
                        _state.Log("model runtime sync deferred while model generations are active");
                    // Keep the last workspace where possible; native runtime readiness must not launch or switch model processes.
                    await _gate.TryTickAsync(_gate.RuntimeWorkingDirectory ?? settings.ProjectsRoot, ct);
                }
                else if (settingsError is not null)
                {
                    _gate.ReportUnavailable(settingsError);
                }
                var host = HostLoadSampler.Sample();
                string? workstationJson = null;
                if (settings is not null)
                {
                    var workstation = JsonSerializer.SerializeToNode(settings, DaemonJson.Camel) as JsonObject
                        ?? new JsonObject();
                    try
                    {
                        workstation["projectMcpApprovals"] =
                            JsonSerializer.SerializeToNode(ProjectMcpApprovalStore.GetReports(), DaemonJson.Camel);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        workstation["projectMcpApprovals"] = new JsonArray();
                        _state.Log($"local MCP approvals could not be reported; execution remains fail-closed: {exception.GetType().Name}");
                    }
                    workstationJson = workstation.ToJsonString(DaemonJson.Camel);
                }

                var heartbeat = await _http.PostAsJsonAsync(ApiRoutes.DeviceHeartbeat, new WorkstationHeartbeatRequest(
                    WorkstationProbe.ProbeJson(
                        _modelRuntime.StatusWire(), HostLoadSampler.ToWire(host), _gate.RuntimeStatusWire(), _metrics.Wire()),
                    workstationJson,
                    DaemonInstance.Id), ct);
                var code = (int)heartbeat.StatusCode;
                _state.Publish(s => s with
                {
                    Connected = heartbeat.IsSuccessStatusCode,
                    HeartbeatStatus = code,
                    LastHeartbeatAt = _timing.TimeProvider.GetLocalNow(),
                    ModelRuntime = _modelRuntime.Status,
                    Host = host,
                    Error = heartbeat.IsSuccessStatusCode ? null : $"heartbeat {code}"
                });
                if (!heartbeat.IsSuccessStatusCode)
                    _state.Log($"heartbeat {code}");
                await _timing.DelayAsync(_timing.HeartbeatInterval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _state.Log(ex.ToString());
                _state.Publish(s => s with { Connected = false, Error = ex.Message });
                try { await _timing.DelayAsync(_timing.ErrorBackoffInterval, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
