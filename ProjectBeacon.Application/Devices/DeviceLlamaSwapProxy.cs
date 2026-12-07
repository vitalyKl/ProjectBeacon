namespace ProjectBeacon.Application.Devices;

using System.Text.Json;
using Application.Common;
using Domain.Enums;
using Application.Persistence;
using Application.Runtime;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Serves llama-swap status and controls only on an online workstation explicitly attached to the current project.
/// </summary>
public sealed class DeviceLlamaSwapProxy : ILlamaSwapProxy
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ICommandDispatcher _dispatcher;

    public DeviceLlamaSwapProxy(
        IBeaconDbFactory dbFactory,
        ICommandDispatcher dispatcher)
    {
        _dbFactory = dbFactory;
        _dispatcher = dispatcher;
    }

    public async Task<LlamaSwapStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var runtime = await FindOnlineRuntimeAsync(ct);
        if (runtime is null)
            return new LlamaSwapStatusDto(false, false, null, null, null, "Attach an online workstation to this project to see runtime status.");
        var parsed = ParseProbe(runtime.Value.Device.ProbeJson) ?? new LlamaSwapStatusDto(false, false, null, null, null,
            "Connected project runtime has not reported llama-swap status.");
        return parsed with { DeviceName = runtime.Value.Device.Name };
    }

    public Task<bool> ReloadAsync(CancellationToken ct = default) =>
        SendAsync(WorkstationCommandKind.ReloadProxy, ct);

    public Task<bool> UnloadAsync(CancellationToken ct = default) =>
        SendAsync(WorkstationCommandKind.UnloadProxy, ct);

    private async Task<bool> SendAsync(WorkstationCommandKind kind, CancellationToken ct)
    {
        var runtime = await FindOnlineRuntimeAsync(ct);
        if (runtime is null)
            return false;
        var device = runtime.Value.Device;
        var queued = await _dispatcher.SendAsync<Result<WorkstationCommandDto>>(
            new EnqueueCommandCommand(new EnqueueCommandRequest(device.Id, device.UserId, kind, "{}", runtime.Value.ProjectId)), ct);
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

    private async Task<(Guid ProjectId, Domain.Entities.Devices.DaemonDevice Device)?> FindOnlineRuntimeAsync(
        CancellationToken ct)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (db.FilterProjectId is not { } projectId || projectId == Guid.Empty)
            return null;

        var runtimeIds = await db.ProjectRuntimes.IgnoreQueryFilters()
            .Where(runtime => runtime.ProjectId == projectId)
            .Select(runtime => runtime.DeviceId)
            .ToListAsync(ct);
        if (runtimeIds.Count == 0)
            return null;

        // Project membership alone is not consent to inspect or control a user's
        // workstation. Only an explicit ProjectRuntime binding makes a device
        // available to the project; if all attached runtimes are offline, fail closed.
        var runtimeDevices = await db.DaemonDevices
            .Where(device => runtimeIds.Contains(device.Id))
            .ToListAsync(ct);
        var onlineRuntime = runtimeDevices
            .Where(device => device.IsOnline(DateTime.UtcNow))
            .OrderByDescending(device => device.LastHeartbeatAt)
            .FirstOrDefault();
        return onlineRuntime is null ? null : (projectId, onlineRuntime);
    }

    public static LlamaSwapStatusDto? ParseProbe(string probeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(probeJson) ? "{}" : probeJson);
            var host = doc.RootElement.TryGetProperty("hostLoad", out var hostEl)
                ? ParseHost(hostEl)
                : null;
            if (!doc.RootElement.TryGetProperty("llamaSwapStatus", out var status))
                return host is null ? null : new LlamaSwapStatusDto(false, false, null, null, null, null, null, host);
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
            return new LlamaSwapStatusDto(available, healthy, loaded, memory, lastSwap, error, models, host);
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
                if (!string.IsNullOrWhiteSpace(name))
                    list.Add(new LoadedModelStatus(name, state ?? "ready"));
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
