namespace ProjectBeacon.Application.Devices;

using System.Text.Json;
using Application.Common;
using Domain.Enums;
using Application.Persistence;
using Application.Runtime;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Serves local model runtime status and controls only on an online workstation explicitly attached to the current project.
/// </summary>
public sealed class DeviceModelProxy : IModelProxy
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ICommandDispatcher _dispatcher;

    public DeviceModelProxy(
        IBeaconDbFactory dbFactory,
        ICommandDispatcher dispatcher)
    {
        _dbFactory = dbFactory;
        _dispatcher = dispatcher;
    }

    public Task<ModelRuntimeStatusDto> GetStatusAsync(CancellationToken ct = default) =>
        GetStatusAsync(null, ct);

    public async Task<ModelRuntimeStatusDto> GetStatusAsync(Guid? deviceId, CancellationToken ct = default)
    {
        var resolution = await FindOnlineRuntimeAsync(deviceId, ct);
        if (resolution.Device is null)
            return new ModelRuntimeStatusDto(false, false, null, null, null, resolution.Error);
        var parsed = ParseProbe(resolution.Device.ProbeJson) ?? new ModelRuntimeStatusDto(false, false, null, null, null,
            "Connected project runtime has not reported model runtime status.");
        return parsed with { DeviceName = resolution.Device.Name };
    }

    public Task<bool> ReloadAsync(CancellationToken ct = default) =>
        ReloadAsync(null, ct);

    public Task<bool> ReloadAsync(Guid? deviceId, CancellationToken ct = default) =>
        SendAsync(WorkstationCommandKind.ReloadProxy, deviceId, ct);

    public Task<bool> UnloadAsync(CancellationToken ct = default) =>
        UnloadAsync(null, ct);

    public Task<bool> UnloadAsync(Guid? deviceId, CancellationToken ct = default) =>
        SendAsync(WorkstationCommandKind.UnloadProxy, deviceId, ct);

    private async Task<bool> SendAsync(WorkstationCommandKind kind, Guid? deviceId, CancellationToken ct)
    {
        var resolution = await FindOnlineRuntimeAsync(deviceId, ct);
        if (resolution.Device is null)
            return false;
        var runtime = (ProjectId: resolution.ProjectId!.Value, Device: resolution.Device);
        var device = runtime.Device;
        var queued = await _dispatcher.SendAsync<Result<WorkstationCommandDto>>(
            new EnqueueCommandCommand(new EnqueueCommandRequest(device.Id, device.UserId, kind, "{}", runtime.ProjectId)), ct);
        if (!queued.Success)
            return false;
        for (var i = 0; i < 40; i++)
        {
            var got = await _dispatcher.SendAsync<Result<WorkstationCommandDto>>(
                new GetCommandCommand(new GetCommandRequest(queued.Value!.Id, device.UserId)), ct);
            if (!got.Success)
                return false;
            if (got.Value!.Status == WorkstationCommandStatus.Succeeded)
                return true;
            if (got.Value.Status is WorkstationCommandStatus.Failed or WorkstationCommandStatus.Cancelled)
                return false;
            await Task.Delay(250, ct);
        }
        return false;
    }

    private sealed record RuntimeResolution(
        Guid? ProjectId,
        Domain.Entities.Devices.DaemonDevice? Device,
        string? Error);

    private async Task<RuntimeResolution> FindOnlineRuntimeAsync(Guid? requestedDeviceId, CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (db.FilterProjectId is not { } projectId || projectId == Guid.Empty)
            return new RuntimeResolution(null, null, "Select a project before inspecting its workstation runtime.");

        var runtimeIds = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(runtime => runtime.ProjectId == projectId)
            .Select(runtime => runtime.DeviceId)
            .ToListAsync(ct);
        if (runtimeIds.Count == 0)
            return new RuntimeResolution(projectId, null, "Attach a workstation to this project before inspecting runtime status.");

        if (requestedDeviceId is { } requested && !runtimeIds.Contains(requested))
            return new RuntimeResolution(projectId, null, "The selected workstation is not attached to this project.");

        // Project membership alone is not consent to inspect or control a user's
        // workstation. Only an exact ProjectRuntime binding is eligible.
        var eligibleIds = requestedDeviceId is { } selected
            ? new[] { selected }
            : runtimeIds.ToArray();
        var runtimeDevices = await db.DaemonDevices
            .Where(device => eligibleIds.Contains(device.Id))
            .ToListAsync(ct);
        var onlineRuntimes = runtimeDevices
            .Where(device => device.IsOnline(DateTime.UtcNow))
            .ToList();

        if (requestedDeviceId is { } requestedId)
        {
            var selectedDevice = onlineRuntimes.FirstOrDefault(device => device.Id == requestedId);
            return selectedDevice is null
                ? new RuntimeResolution(projectId, null, "The selected project workstation is offline.")
                : new RuntimeResolution(projectId, selectedDevice, null);
        }

        if (onlineRuntimes.Count > 1)
            return new RuntimeResolution(
                projectId, null,
                "Multiple project workstations are online. Select the workstation to inspect or control.");

        if (onlineRuntimes.Count == 0)
            return new RuntimeResolution(projectId, null, "No attached project workstation is online.");

        return new RuntimeResolution(projectId, onlineRuntimes[0], null);
    }

    public static ModelRuntimeStatusDto? ParseProbe(string probeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(probeJson) ? "{}" : probeJson);
            var host = doc.RootElement.TryGetProperty("hostLoad", out var hostEl)
                ? ParseHost(hostEl)
                : null;
            if (!doc.RootElement.TryGetProperty("llamaSwapStatus", out var status))
                return host is null ? null : new ModelRuntimeStatusDto(false, false, null, null, null, null, null, host);
            var available = status.TryGetProperty("available", out var a) && a.GetBoolean();
            var healthy = status.TryGetProperty("healthy", out var h) && h.GetBoolean();
            var loaded = status.TryGetProperty("loadedModel", out var m) ? m.GetString() : null;
            var memory = status.TryGetProperty("memory", out var mem) ? mem.GetString() : null;
            DateTime? lastSwap = null;
            if (status.TryGetProperty("lastSwap", out var swap) && swap.ValueKind == JsonValueKind.String
                && DateTime.TryParse(swap.GetString(), out var parsed))
                lastSwap = parsed.ToUniversalTime();
            var error = status.TryGetProperty("error", out var err) ? err.GetString() : null;
            var models = ParseLoadedModels(status, loaded);
            return new ModelRuntimeStatusDto(available, healthy, loaded, memory, lastSwap, error, models, host);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<LoadedModelStatus> ParseLoadedModels(JsonElement status, string? loaded)
    {
        if (status.TryGetProperty("loadedModels", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var list = new List<LoadedModelStatus>();
            foreach (var el in arr.EnumerateArray())
            {
                var name = el.TryGetProperty("name", out var n) ? n.GetString() : null;
                var state = el.TryGetProperty("state", out var s) ? s.GetString() : "ready";
                var runtimeKey = el.TryGetProperty("runtimeKey", out var key) ? key.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name))
                    list.Add(new LoadedModelStatus(name, state ?? "ready", runtimeKey));
            }
            if (list.Count > 0)
                return list;
        }
        if (string.IsNullOrWhiteSpace(loaded))
            return [];
        return loaded.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(name => new LoadedModelStatus(name, "ready"))
            .ToList();
    }

    private static HostLoadDto? ParseHost(JsonElement host)
    {
        if (host.ValueKind != JsonValueKind.Object)
            return null;
        double? cpu = DevicePayloadReader.ReadDouble(host, "cpuPercent");
        long? ramUsed = DevicePayloadReader.ReadLong(host, "ramUsedBytes");
        long? ramTotal = DevicePayloadReader.ReadLong(host, "ramTotalBytes");
        DateTimeOffset? sampled = null;
        if (host.TryGetProperty("sampledAt", out var atEl) && atEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(atEl.GetString(), out var parsed))
            sampled = parsed;
        GpuLoadDto? gpu = null;
        if (host.TryGetProperty("gpu", out var gpuEl) && gpuEl.ValueKind == JsonValueKind.Object)
        {
            var name = gpuEl.TryGetProperty("name", out var n) ? n.GetString() : null;
            double? util = DevicePayloadReader.ReadDouble(gpuEl, "utilizationPercent");
            long? gUsed = DevicePayloadReader.ReadLong(gpuEl, "memoryUsedBytes");
            long? gTotal = DevicePayloadReader.ReadLong(gpuEl, "memoryTotalBytes");
            if (name is not null || util is not null || gUsed is not null)
                gpu = new GpuLoadDto(name, util, gUsed, gTotal);
        }
        if (cpu is null && ramUsed is null && ramTotal is null && gpu is null)
            return null;
        return new HostLoadDto(cpu, ramUsed, ramTotal, gpu, sampled);
    }
}
